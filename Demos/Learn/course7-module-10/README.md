# Course 7, Module 10 — The server around the schema (lab)

Goal: not every package is a product. A **DBA package** carries the configuration a class of server should have,
whatever products run on it. You'll declare server settings, report on them before you fix anything, enforce one,
meet a setting that waits for a restart and a server the deploy refuses to touch, serve two classes of server from one
package, set a database option, and capture a reference server's settings with SchemaTongs. On SQL Server you'll also
capture an Agent job, watch a deploy put a hand-edited copy back, then change the job in the package.

All four engines, each in its own folder, every server a **throwaway**: a changed server setting outlives the lab and
every other lab on that server, so this module never touches the shared sandbox.

## Before you start

- Docker is running. The CLI is on your PATH and answers **2026.12.0** (`schemaquench --version`); until that release
  is out, run this lab on a CLI built from `main`.
- Start the four throwaway servers (SQL Server takes a minute or two to come up):

```bash
# from docker
docker compose --profile server-settings up -d
```

  | Engine | Container | Port |
  | --- | --- | --- |
  | SQL Server 2022 (with SQL Server Agent) | `learn-settings-sqlserver` | 11437 |
  | PostgreSQL 16 | `learn-settings-postgres` | 15435 |
  | MySQL 8.0 | `learn-settings-mysql` | 13309 |
  | MariaDB 11.4 | `learn-settings-mariadb` | 13310 |

- Create the database the package's template targets. `LEARN_CONTAINER` points `lab-sql.sh` at the throwaway server:

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver master "IF DB_ID('dba_m10') IS NULL CREATE DATABASE dba_m10"
LEARN_CONTAINER=learn-settings-postgres ../lab-sql.sh postgres postgres "CREATE DATABASE dba_m10"
LEARN_CONTAINER=learn-settings-mysql ../lab-sql.sh mysql information_schema "CREATE DATABASE IF NOT EXISTS dba_m10"
LEARN_CONTAINER=learn-settings-mariadb ../lab-sql.sh mariadb information_schema "CREATE DATABASE IF NOT EXISTS dba_m10"
```

Each engine folder has `Package/` (the DBA package), `dba.settings.json` (the deploy's settings) and
`tongs.settings.json` (for Step 8).

## Step 1: Report before you fix

`Package/ServerSettings.json` sits beside `Product.json` and lists the settings this class of server should have.
SQL Server's:

```json
{ "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "50", "Fix": false, "OnDrift": "Warn" },
{ "Kind": "Configuration", "Name": "optimize for ad hoc workloads", "Value": "1", "Fix": false, "OnDrift": "Warn" }
```

`Fix: false` means report only. `OnDrift: Warn` means a difference is a warning. Both are required on every setting,
so a policy is never assumed. The other engines declare the same shape for their own settings: PostgreSQL `work_mem`
and `log_min_duration_statement` (`Kind: Parameter`), MySQL and MariaDB `max_connections` and `long_query_time`
(`Kind: Variable`).

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```
WARNING:   Server setting Configuration 'cost threshold for parallelism' is 5, declared 50 (not fixed)
WARNING:   Server setting Configuration 'optimize for ad hoc workloads' is 0, declared 1 (not fixed)
```

Nothing changed. You know how this server differs, and the deployment summary's `settingOutcomes` counts it
(`"drift": 2`), so a pipeline can tell "in line" from "different" without reading the log. A setting the file doesn't
list is never read or changed.

## Step 2: Enforce one

Make the first setting enforced:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json set "Settings[Name=cost threshold for parallelism].Fix" true -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json set "Settings[Name=work_mem].Fix" true -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json set "Settings[Name=max_connections].Fix" true -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json set "Settings[Name=max_connections].Fix" true -->
```json
{ "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "50", "Fix": true, "OnDrift": "Warn" }
```

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```
  Server setting Configuration 'cost threshold for parallelism': 5 -> 50
WARNING:   Server setting Configuration 'optimize for ad hoc workloads' is 0, declared 1 (not fixed)
```

PostgreSQL logs `'work_mem': 4096 -> 16MB` (the old value in the server's unit, kB), MySQL
`'max_connections': 151 -> 300`. MariaDB adds `; the value reverts at the next restart`: it has no `SET PERSIST`,
so a deploy's change lives until the server restarts, and the next deploy after a restart puts it back. Deploy again
and the enforced setting is silent: it matches.

## Step 3: A setting that waits for a restart

Some settings only take effect when the server starts. Add one, enforced:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json append Settings '{"Kind": "Configuration", "Name": "user connections", "Value": "500", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json append Settings '{"Kind": "Parameter", "Name": "shared_buffers", "Value": "256MB", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json append Settings '{"Kind": "Variable", "Name": "back_log", "Value": "200", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json append Settings '{"Kind": "Variable", "Name": "back_log", "Value": "200", "Fix": true, "OnDrift": "Warn"}' -->
```json
{ "Kind": "Configuration", "Name": "user connections", "Value": "500", "Fix": true, "OnDrift": "Warn" }
```

(PostgreSQL `shared_buffers` `256MB`; MySQL and MariaDB `back_log` `200`.)

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```
WARNING:   Server setting Configuration 'user connections' set to 500; takes effect after a restart (running value 0)
```

It's set, and the log says it isn't in effect yet, with the value the server is running now. PostgreSQL and MySQL say
the same (MySQL persists it for the next start with `SET PERSIST_ONLY`). MariaDB can't persist a read-only variable
at all, so it says so: `cannot be fixed on this server: read-only variable; set it in the server's option file`.
Under `OnDrift: Error` a restart-pending setting stops the deploy, so nothing builds on a setting that isn't in effect.

## Step 4: Refuse a misconfigured server

Report-only can also mean "don't deploy here". Grade the second setting `Error`:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json set "Settings[Name=optimize for ad hoc workloads].OnDrift" '"Error"' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json set "Settings[Name=log_min_duration_statement].OnDrift" '"Error"' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json set "Settings[Name=long_query_time].OnDrift" '"Error"' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json set "Settings[Name=long_query_time].OnDrift" '"Error"' -->
```json
{ "Kind": "Configuration", "Name": "optimize for ad hoc workloads", "Value": "1", "Fix": false, "OnDrift": "Error" }
```

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 2
```

```
ERROR: FAILED: Server settings stopped the deploy on localhost,11437: Server setting Configuration 'optimize for ad hoc workloads' is 0, declared 1 (not fixed)
```

A report-only `Error` that has drifted stops the step **before any setting is changed**, so a refused deploy never
leaves a server half-configured. Put it back to `Warn`:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json set "Settings[Name=optimize for ad hoc workloads].OnDrift" '"Warn"' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json set "Settings[Name=log_min_duration_statement].OnDrift" '"Warn"' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json set "Settings[Name=long_query_time].OnDrift" '"Warn"' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json set "Settings[Name=long_query_time].OnDrift" '"Warn"' -->
```json
{ "Kind": "Configuration", "Name": "optimize for ad hoc workloads", "Value": "1", "Fix": false, "OnDrift": "Warn" }
```

## Step 5: Catch a bad value before a deploy

Some mistakes don't need a server to find. Give the enforced setting an extra zero:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json set "Settings[Name=cost threshold for parallelism].Value" '"50000"' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json set "Settings[Name=work_mem].Value" '"16kB"' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json set "Settings[Name=max_connections].Value" '"3000000"' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json set "Settings[Name=max_connections].Value" '"3000000"' -->
```json
{ "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "50000", "Fix": true, "OnDrift": "Warn" }
```

(PostgreSQL `work_mem` `16kB`, where `16MB` was meant; MySQL and MariaDB `max_connections` `3000000`.)

```bash
# from course7-module-10/<engine>
schemaquench --Validate --ConfigFile:dba.settings.json
# exit 0
```

```
WARN [SS-SET-005] ServerSettings.json / Configuration 'cost threshold for parallelism': cost threshold for parallelism = 50000: above the maximum 32767, on every SQL Server version SchemaSmith supports. A deploy does not send it: it reports that the setting cannot be fixed, and the server keeps its value.
0 error(s), 1 warning(s)
```

`--Validate` reads the package, not the server. It knows each engine's limits for the settings it catalogs, on every
version SchemaSmith supports, so the extra zero shows up in review instead of in a deploy. PostgreSQL reports
`below the minimum 64 (kB)`, MySQL and MariaDB `above the maximum 100000`. If the value reaches a deploy anyway, the
deploy checks it against the server's own version and never sends it: the log says
`cannot be fixed on this server: ... so it is not sent`, and the server keeps the value it had. It's a warning, so
the exit code stays 0. Put the value back:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json set "Settings[Name=cost threshold for parallelism].Value" '"50"' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json set "Settings[Name=work_mem].Value" '"16MB"' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json set "Settings[Name=max_connections].Value" '"300"' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json set "Settings[Name=max_connections].Value" '"300"' -->
```json
{ "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "50", "Fix": true, "OnDrift": "Warn" }
```

## Step 6: Two classes of server, one package

An OLTP server and a warehouse want different parallelism. Declare the setting twice, each variant gated on which
class the server is. In production the gate usually reads the server's name
(`SELECT CASE WHEN @@SERVERNAME LIKE 'OLTP%' THEN 1 ELSE 0 END`). One throwaway server can't have two names, so this
lab gates on a script token instead. Declare it in `Package/Product.json`, with `OLTP` as the default:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/Product.json set ScriptTokens '{"ServerClass": "OLTP"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/Product.json set ScriptTokens '{"ServerClass": "OLTP"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/Product.json set ScriptTokens '{"ServerClass": "OLTP"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/Product.json set ScriptTokens '{"ServerClass": "OLTP"}' -->
```json
"ScriptTokens": { "ServerClass": "OLTP" }
```

A pipeline for another class overrides it. A settings file or a `SmithySettings_ScriptTokens__` variable can only
override a token the package declares; it never adds one. Now the two variants, each gated on the token. It's the
same mechanism, with the class coming from configuration rather than the server:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json append Settings $'{"Kind": "Configuration", "Name": "max degree of parallelism", "Value": "8", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'OLTP\' THEN 1 ELSE 0 END", "VariantName": "OLTP class"}' -->
<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/ServerSettings.json append Settings $'{"Kind": "Configuration", "Name": "max degree of parallelism", "Value": "0", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'Warehouse\' THEN 1 ELSE 0 END", "VariantName": "Warehouse class"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json append Settings $'{"Kind": "Parameter", "Name": "max_parallel_workers_per_gather", "Value": "0", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'OLTP\' THEN 1 ELSE 0 END", "VariantName": "OLTP class"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/ServerSettings.json append Settings $'{"Kind": "Parameter", "Name": "max_parallel_workers_per_gather", "Value": "4", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'Warehouse\' THEN 1 ELSE 0 END", "VariantName": "Warehouse class"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json append Settings $'{"Kind": "Variable", "Name": "tmp_table_size", "Value": "16777216", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'OLTP\' THEN 1 ELSE 0 END", "VariantName": "OLTP class"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/ServerSettings.json append Settings $'{"Kind": "Variable", "Name": "tmp_table_size", "Value": "268435456", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'Warehouse\' THEN 1 ELSE 0 END", "VariantName": "Warehouse class"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json append Settings $'{"Kind": "Variable", "Name": "tmp_table_size", "Value": "16777216", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'OLTP\' THEN 1 ELSE 0 END", "VariantName": "OLTP class"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/ServerSettings.json append Settings $'{"Kind": "Variable", "Name": "tmp_table_size", "Value": "268435456", "Fix": true, "OnDrift": "Warn", "ShouldApplyExpression": "SELECT CASE WHEN \'{{ServerClass}}\' = \'Warehouse\' THEN 1 ELSE 0 END", "VariantName": "Warehouse class"}' -->
```json
{ "Kind": "Configuration", "Name": "max degree of parallelism", "Value": "8", "Fix": true, "OnDrift": "Warn",
  "ShouldApplyExpression": "SELECT CASE WHEN '{{ServerClass}}' = 'OLTP' THEN 1 ELSE 0 END", "VariantName": "OLTP class" },
{ "Kind": "Configuration", "Name": "max degree of parallelism", "Value": "0", "Fix": true, "OnDrift": "Warn",
  "ShouldApplyExpression": "SELECT CASE WHEN '{{ServerClass}}' = 'Warehouse' THEN 1 ELSE 0 END", "VariantName": "Warehouse class" }
```

(PostgreSQL varies `max_parallel_workers_per_gather`, 0 for OLTP and 4 for the warehouse; MySQL and MariaDB vary
`tmp_table_size`, 16 MB and 256 MB.) Deploy as the OLTP class, the token's default:

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

On SQL Server: `'max degree of parallelism': 0 -> 8`. Now the same package on a warehouse server. The pipeline for
that class sets the token:

```bash
# from course7-module-10/<engine>
SmithySettings_ScriptTokens__ServerClass=Warehouse schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

`'max degree of parallelism': 8 -> 0`. A server where no variant applies leaves the setting alone: deploy as
`Reporting` and there's no line at all. And if two variants apply, the step stops before changing anything and names
both: `variants 'OLTP class' and 'Warehouse class' both apply`. An overlapping gate is caught the first time it
matters, not quietly resolved one way.

## Step 7: A database setting

`Package/Templates/Main/DatabaseSettings.json` describes every database the template deploys to. Add one:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" sqlserver/Package/Templates/Main/DatabaseSettings.json append Settings '{"Kind": "Option", "Name": "RECOVERY", "Value": "SIMPLE", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" postgres/Package/Templates/Main/DatabaseSettings.json append Settings '{"Kind": "Parameter", "Name": "work_mem", "Value": "32MB", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" mysql/Package/Templates/Main/DatabaseSettings.json append Settings '{"Kind": "Option", "Name": "COLLATE", "Value": "utf8mb4_unicode_ci", "Fix": true, "OnDrift": "Warn"}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" mariadb/Package/Templates/Main/DatabaseSettings.json append Settings '{"Kind": "Option", "Name": "COLLATE", "Value": "utf8mb4_unicode_ci", "Fix": true, "OnDrift": "Warn"}' -->
```json
{ "Kind": "Option", "Name": "RECOVERY", "Value": "SIMPLE", "Fix": true, "OnDrift": "Warn" }
```

(PostgreSQL sets `work_mem` for this database, `Kind: Parameter`; MySQL and MariaDB set the database's default
`COLLATE`.)

```bash
# from course7-module-10/<engine>
schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```
[localhost,11437].[dba_m10]     Database setting Option 'RECOVERY': FULL -> SIMPLE
```

Database settings run in each database right after its `Setup` scripts, before the first object, so everything the
deploy builds sees them.

## Step 8: Capture a reference server

You rarely start from a blank file. Point SchemaTongs at the server you trust. `tongs.settings.json` turns on
`ShouldCast:ServerSettings` and `ShouldCast:DatabaseSettings`, with `SettingsDefaultPolicy: Report` so every captured
setting starts report-only:

```bash
# from course7-module-10/<engine>
schematongs --ConfigFile:tongs.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```bash
# from course7-module-10/<engine>
cat Captured/ServerSettings.json
cat Captured/Templates/Main/DatabaseSettings.json
```

The capture holds only what differs from the engine's defaults, and nothing that names the machine itself, like
paths, ports and locale. On SQL Server and PostgreSQL that's exactly what the earlier steps changed. The MySQL and
MariaDB images also set a few variables in their option files, so those come along too: `skip_name_resolve` on
both, plus `host_cache_size` and `expire_logs_days` on MariaDB. That's the point of capturing: it records what the
server actually runs with, including what nobody remembers setting. Commit it, review it like any other
change, and the next capture from the reference server shows every setting that moved, as a diff.

## Step 9 (SQL Server): the server's own objects

A class of SQL Server is more than its settings. `tongs.settings.json` on SQL Server also turns on
`ShouldCast:ServerObjects`, which scripts Agent jobs, operators, alerts, server triggers, audits and Extended Events
sessions. Give the reference server a job, then capture again:

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "EXEC msdb.dbo.sp_add_job @job_name = N'Nightly index maintenance', @description = N'Rebuild fragmented indexes'; EXEC msdb.dbo.sp_add_jobstep @job_name = N'Nightly index maintenance', @step_name = N'Rebuild', @subsystem = N'TSQL', @database_name = N'dba_m10', @command = N'SELECT 1;'; EXEC msdb.dbo.sp_add_jobserver @job_name = N'Nightly index maintenance'"
```

```bash
# from course7-module-10/sqlserver
schematongs --ConfigFile:tongs.settings.json --LogPath:"$PWD/logs"
# exit 0
```

The job is now `Captured/AgentJobs/Nightly index maintenance.sql`, in a product folder that runs on every server the
product deploys to. Somebody "fixes" the job by hand on a server:

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "EXEC msdb.dbo.sp_update_jobstep @job_name = N'Nightly index maintenance', @step_id = 1, @command = N'SELECT 99;'"
```

Deploy the captured package to it:

```bash
# from course7-module-10/sqlserver
SmithySettings_SchemaPackagePath=./Captured schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "SELECT s.command FROM msdb.dbo.sysjobsteps s JOIN msdb.dbo.sysjobs j ON j.job_id = s.job_id WHERE j.name = N'Nightly index maintenance'"
# → SELECT 1;
```

The job is back as it was captured, updated in place, so its history stays attached. A job running when the deploy
reaches it is left alone until the next deploy.

The captured file is also where you change the job. Its settings, steps and schedules sit as values at the top of the
script, and the script compares the server's job with those values. Note the job's id and when it was last modified:

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "SELECT j.job_id, j.date_modified, s.command FROM msdb.dbo.sysjobs j JOIN msdb.dbo.sysjobsteps s ON s.job_id = j.job_id WHERE j.name = N'Nightly index maintenance'"
```

Open `sqlserver/Captured/AgentJobs/Nightly index maintenance.sql` and, in the `INSERT @steps` row, change the step's
command from `N'SELECT 1;'` to `N'SELECT 2;'`. Then deploy:

<!-- walk[sqlserver]: sed -i "s/N'SELECT 1;'/N'SELECT 2;'/" "sqlserver/Captured/AgentJobs/Nightly index maintenance.sql" -->

```bash
# from course7-module-10/sqlserver
SmithySettings_SchemaPackagePath=./Captured schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "SELECT j.job_id, j.date_modified, s.command FROM msdb.dbo.sysjobs j JOIN msdb.dbo.sysjobsteps s ON s.job_id = j.job_id WHERE j.name = N'Nightly index maintenance'"
# → SELECT 2; (the same job_id as before, and a later date_modified)
```

Same job, so the same history, with the new command. Deploy once more and run the query again: the row doesn't
change, because the job now matches the file and the script leaves it alone.

```bash
# from course7-module-10/sqlserver
SmithySettings_SchemaPackagePath=./Captured schemaquench --ConfigFile:dba.settings.json --LogPath:"$PWD/logs"
# exit 0
```

```bash
# from course7-module-10
LEARN_CONTAINER=learn-settings-sqlserver ../lab-sql.sh sqlserver msdb "SELECT j.job_id, j.date_modified, s.command FROM msdb.dbo.sysjobs j JOIN msdb.dbo.sysjobsteps s ON s.job_id = j.job_id WHERE j.name = N'Nightly index maintenance'"
# → SELECT 2; (the same job_id and date_modified as the last query)
```

Commit that edit and every server the product deploys to gets the new step. Jobs are the server objects you edit in
the package. An audit or Extended Events session script carries a fingerprint of the object as captured instead, so
change one of those on the reference server and capture again. Credentials, proxies, linked servers and Database Mail
are never scripted.

## Clean up

```bash
# from docker
docker compose rm -sfv sqlserver-settings postgres-settings mysql-settings mariadb-settings
```

That removes the four servers and everything on them. Put the package files back with `git checkout -- .` from this
folder if you want to run the module again.

## The principle

A package can describe the server around the schema, not just the schema. Declare the settings a class of server
should have, report before you fix, choose per setting whether a difference is fixed, reported, or a reason not to
deploy, and let one package serve several classes with gated variants. Capture a server you trust instead of writing
the file by hand, then treat what you captured as source: a job changes in the package, and every server follows.
