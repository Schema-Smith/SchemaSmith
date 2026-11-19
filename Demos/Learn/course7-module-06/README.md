# Course 7, Module 6 — Reading the deployment summary report (lab)

Goal: roll a real, mixed change across the whole fleet — a new table, a new unique index, a widened column, a new column, a dropped index, and a re-applied view — with one tenant pre-seeded to fail, then read the run's structured receipt end to end. You'll pull apart `SchemaQuench - Summary.json`: the run verdict, every target's outcome, where the milliseconds went, the failure as data, and — the centerpiece — the verified `objectChanges` audit. SQL Server, then PostgreSQL, MySQL, and MariaDB.

This is the reporting capstone of Course 7. Module 5 taught you to *hunt* a failure through `Failures.log`, checkpoints, and artifacts. Module 6 opens the one structured file that names every target's fate and every verified change in a single read — the file a dashboard or a release gate parses without a human scrolling logs.

## Before you start

> **Engine floor:** on your own server this lab needs **SQL Server 2017+** (it uses `CREATE OR ALTER`, which 2016 only gained in SP1). Other engines run it at any supported version. The Docker sandbox is already above the floor.

- The [sandbox](../docker) is up and verified (all four engines healthy).
- The fleet exists — run [`../course7-setup`](../course7-setup) once if you haven't already (`fleet_tenant_001`–`005` on every engine).
- **The CLI is on your PATH** — `schemaquench --version` answers **2.8.0** or later.

Each engine folder ships a `baseline/` package (the established fleet state, including an `IX_Customer_FullName` index the rollout will drop), an `after/` package (the mixed rollout), two settings files, and a drift + reset helper for the one tenant staged to fail.

| File | What it's for |
| --- | --- |
| `baseline/` | The established Shop package — has `IX_Customer_FullName`, no `ShipmentEvent`, no `UQ_Customer_Email`. |
| `after/` | The rollout: adds `ShipmentEvent` + `UQ_Customer_Email`, widens `Customer.FullName`, adds `Customer.Region`, drops `IX_Customer_FullName`, re-applies the `vw_ActiveProducts` view. |
| `quench.settings.baseline.json` | Fleet run against `baseline/`. |
| `quench.settings.after.json` | Fleet run against `after/` (wires `ArtifactPath`). |
| `quench.settings.after.whatif.json` | Same fleet run against `after/`, in preview mode — the `after` config plus `"WhatIfONLY": true`. Nothing gets applied. |
| `drift-tenant-003.sql` | Plants duplicate emails in `fleet_tenant_003` so its `UQ_Customer_Email` can't build. |
| `reset-tenant-003.sql` | Clears the duplicates so a re-run converges to an all-Success summary. |

## Step 1: Deploy the baseline

Land the `baseline/` package fleet-wide so every tenant starts at the same known state:

```bash
# from course7-module-06/<engine>
schemaquench --ConfigFile:quench.settings.baseline.json
```

All five tenants deploy cleanly, exit `0`.

## Step 2: Preview the rollout with WhatIf

Before you touch a single tenant, ask SchemaQuench what the rollout would do without doing it. `quench.settings.after.whatif.json` — already shipped in every engine folder — is the same `after/` config with one flag added, `"WhatIfONLY": true`. Run it against the fleet exactly as it stands after Step 1 — clean baseline, no drift staged yet:

```bash
# from course7-module-06/<engine>
schemaquench --ConfigFile:quench.settings.after.whatif.json --report:./out/whatif-summary --BottleneckThresholdMs=800
```

Open `out/whatif-summary.md` first — the human receipt, same `Object Changes` block you'll read for real in Step 5, and under it the changes by name:

```text
## Object Changes
- Created: tables=5, columns=5, indexes=5, constraints=5, foreignKeys=0, procedures=0, views=0, functions=0
- Modified: tables=0, columns=5
- Dropped: tables=0, columns=0, indexes=5, constraints=0, foreignKeys=0
- Ran (object scripts): 0
- Unchanged (object scripts): 0

## Changes (30)
### localhost,11433 / fleet_tenant_001, fleet_tenant_002, fleet_tenant_003 and 2 more
- index `[dbo].[Customer].[IX_Customer_FullName]` would be dropped
- column `[dbo].[Customer].[FullName]` would be modified
- table `[dbo].[ShipmentEvent]` would be created
- column `[dbo].[Customer].[Region]` would be created
- index `[dbo].[Customer].[UQ_Customer_Email]` would be created
- constraint `[dbo].[ShipmentEvent].[PK_ShipmentEvent]` would be created
```

`## Changes (30)` is the counts turned into names: drops first, then one heading per target. Five tenants with the same six changes share one heading, which names the server once and the tenants in order, so thirty changes read as six lines. A reviewer approves objects, not counts, and this is the section a pull-request comment shows them. On a very large run the list stops at 200 lines and ends with a line counting the rest, which `objectChanges.details` in the JSON still holds.

Now `out/whatif-summary.json` — same section, structured, with the mode that marks it a preview and the itemized actions behind those counts:

```json
"run": { "mode": "WhatIf", "outcome": "Success", "exitCode": 0 },
"objectChanges": {
  "instrumented": true,
  "created":  { "tables": 5, "columns": 5, "indexes": 5, "constraints": 5, "foreignKeys": 0, "procedures": 0, "views": 0, "functions": 0 },
  "modified": { "tables": 0, "columns": 5 },
  "dropped":  { "tables": 0, "columns": 0, "indexes": 5, "constraints": 0, "foreignKeys": 0 },
  "scriptsRan": 0,
  "details": [
    { "objectType": "table",      "objectName": "[dbo].[ShipmentEvent]",                    "action": "wouldCreate", "server": "localhost,11433", "database": "fleet_tenant_001" },
    { "objectType": "column",     "objectName": "[dbo].[Customer].[Region]",                "action": "wouldCreate", "server": "localhost,11433", "database": "fleet_tenant_001" },
    { "objectType": "index",      "objectName": "[dbo].[Customer].[IX_Customer_FullName]",  "action": "wouldDrop",   "server": "localhost,11433", "database": "fleet_tenant_001" },
    { "objectType": "column",     "objectName": "[dbo].[Customer].[FullName]",              "action": "wouldModify", "server": "localhost,11433", "database": "fleet_tenant_001" },
    { "objectType": "index",      "objectName": "[dbo].[Customer].[UQ_Customer_Email]",     "action": "wouldCreate", "server": "localhost,11433", "database": "fleet_tenant_001" },
    { "objectType": "constraint", "objectName": "[dbo].[ShipmentEvent].[PK_ShipmentEvent]", "action": "wouldCreate", "server": "localhost,11433", "database": "fleet_tenant_001" }
  ],
  "scriptsUnchanged": 0
}
```

Those six rows are `fleet_tenant_001`'s — every row names its `server` and `database`, and the list repeats them once per tenant, so each count above is the fleet-wide total across all five.

The view isn't in `details[]`: a preview can't know what a script will do, so the object scripts the deploy would run are listed under `whatIf.wouldApply` instead, one entry per tenant, and each one says why it would run:

```json
"whatIf": {
  "wouldApply": [
    { "scope": "[localhost,11433].[fleet_tenant_001]", "script": ".\\after\\Templates\\Main\\Views\\vw_ActiveProducts.sql", "reason": "missing" },
    ...
  ],
  "wouldSkip": [], "wouldDeliver": []
}
```

`missing` means the view isn't on the tenant yet. A script you edited reads `scriptChanged`, and one somebody changed on the server by hand reads `serverChanged`, so the two no longer look alike. A real run's `"action": "ran"` rows in `details[]` carry the same `reason`.

Now prove it did nothing. Query `fleet_tenant_001` — the first tenant this preview says it would touch — and the after-objects are still absent:

```bash
# from course7-module-06
../lab-sql.sh sqlserver fleet_tenant_001 "SELECT 'ShipmentEvent exists', COUNT(*) FROM sys.tables WHERE name = 'ShipmentEvent' UNION ALL SELECT 'Customer.Region exists', COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customer') AND name = 'Region' UNION ALL SELECT 'IX_Customer_FullName exists', COUNT(*) FROM sys.indexes WHERE name = 'IX_Customer_FullName'"
../lab-sql.sh postgres fleet_tenant_001 "SELECT 'ShipmentEvent exists', COUNT(*) FROM pg_tables WHERE schemaname = 'public' AND tablename = 'shipmentevent' UNION ALL SELECT 'Customer.Region exists', COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'customer' AND column_name = 'region' UNION ALL SELECT 'IX_Customer_FullName exists', COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ix_customer_fullname'"
../lab-sql.sh mysql fleet_tenant_001 "SELECT 'ShipmentEvent exists', COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ShipmentEvent' UNION ALL SELECT 'Customer.Region exists', COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Customer' AND COLUMN_NAME = 'Region' UNION ALL SELECT 'IX_Customer_FullName exists', COUNT(DISTINCT INDEX_NAME) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND INDEX_NAME = 'IX_Customer_FullName'"
../lab-sql.sh mariadb fleet_tenant_001 "SELECT 'ShipmentEvent exists', COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ShipmentEvent' UNION ALL SELECT 'Customer.Region exists', COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Customer' AND COLUMN_NAME = 'Region' UNION ALL SELECT 'IX_Customer_FullName exists', COUNT(DISTINCT INDEX_NAME) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND INDEX_NAME = 'IX_Customer_FullName'"
```

```
ShipmentEvent exists        0
Customer.Region exists      0
IX_Customer_FullName exists 1
```

No `ShipmentEvent`, no `Region`, and the old index is still standing. `WhatIfONLY` computed the whole fleet's worth of change and struck nothing.

This runs the same way on all four engines — PostgreSQL, MySQL, and MariaDB each ship their own `quench.settings.after.whatif.json`, and the report shape is identical; only the dialect in the object names changes.

## Step 3: Stage the one failure

Plant duplicate emails in a single tenant so the rollout's new unique index fails there — and nowhere else. Run the line for your engine:

```bash
# from course7-module-06
../lab-sql.sh sqlserver fleet_tenant_003 --file sqlserver/drift-tenant-003.sql
../lab-sql.sh postgres fleet_tenant_003 --file postgres/drift-tenant-003.sql
../lab-sql.sh mysql fleet_tenant_003 --file mysql/drift-tenant-003.sql
../lab-sql.sh mariadb fleet_tenant_003 --file mariadb/drift-tenant-003.sql
```

## Step 4: Run the rollout and write the report

Deploy `after/` fleet-wide, and pin the report where the sandbox can read it. `--report:` takes a base path with no extension — SchemaSmith writes both `.json` and `.md`. Attach the value with `:` or `=`, never a space: a bare `--report` carries no value, so the report falls back to the default location (the executable's own directory) and `out/` never appears. The lab lowers `BottleneckThresholdMs` far below its 30-second default so a fast five-tenant run still surfaces a long pole:

```bash
# from course7-module-06/<engine>
schemaquench --ConfigFile:quench.settings.after.json --report:./out/deploy-summary --BottleneckThresholdMs=800
```

The run finishes with exit code `2` — four tenants converge, `fleet_tenant_003` fails on its duplicate emails. Now open `out/deploy-summary.json` (and its human-readable twin `out/deploy-summary.md`).

## Step 5: Read the receipt

Read the report top to bottom — it's built to be read in that order:

- **`run`** — `outcome: "PartialFailure"`, `exitCode: 2`. The whole-fleet verdict as fields you can branch on, not a string to grep.
- **`targets[]`** — five entries; four `Success`, `fleet_tenant_003` `Failed`. Filter on `outcome != "Success"` for your failed set.
- **`timing`** — `bySlot` rolls per-slot time fleet-wide (watch the `targetCount`: `ModifiedTables` reaches all 5, the later slots only the 4 that got past the failure); `bottlenecks` lists the slot-on-a-target measurements over your threshold.
- **`failures[]`** — one entry: the same duplicate-key error and phase trail Module 5 chased through `Failures.log`, now as structured data (`artifactPath` is `null` unless the run asked for `--WriteDebugSql`).
- **Applied Before The Failure** (Markdown only) — a failed run rolls nothing back, so `deploy-summary.md` lists what it *did* apply before it stopped: `## Applied Before The Failure (33)`, then `Nothing here was rolled back. --ResumeQuench continues from where the run stopped.`, then a `### localhost,11433 / fleet_tenant_001` heading per target with one line per change under it, written the way `## Changes` writes them (``- view `.\after\Templates\Main\Views\vw_ActiveProducts.sql` ran``, ``- table `[dbo].[ShipmentEvent]` created``, ``- column `[dbo].[Customer].[FullName]` modified``, …). It's the answer to "what state did that leave us in?" before you decide between fixing forward and resuming.

- **No `## Changes` section.** The named list belongs to a run that finished. A run that failed partway lists its work under *Applied Before The Failure* instead, so a reader never mistakes half a rollout for the whole one.

- **`objectChanges`** — the centerpiece. `instrumented: true` means the counts are real. Read them as **fleet-wide totals**: on SQL Server this run reports `created` tables `5` / columns `5` / indexes `4` / constraints `4`, `modified.columns 5`, `dropped.indexes 5`, and `scriptsRan 5`. The two `created` buckets that read `4` instead of `5` (`UQ_Customer_Email`, `PK_ShipmentEvent`) are short by exactly the one tenant that died at the index phase — the counts name the failure before you read a single error. Note `created.views` stays `0` even though the view ran on every tenant: an object script is reported as **`scriptsRan`** / `"action": "ran"`, never "created", because a re-applied script can't be known to have changed anything. `created.columns` and `modified.columns` count different work on different columns — the new `Customer.Region` versus the widened `Customer.FullName` — so a release that adds and reshapes shows both.

## Step 6 (optional): clear the failure and re-read

Reset the one tenant and re-run to watch the summary go all-green:

```bash
# from course7-module-06
../lab-sql.sh sqlserver fleet_tenant_003 --file sqlserver/reset-tenant-003.sql
../lab-sql.sh postgres fleet_tenant_003 --file postgres/reset-tenant-003.sql
../lab-sql.sh mysql fleet_tenant_003 --file mysql/reset-tenant-003.sql
../lab-sql.sh mariadb fleet_tenant_003 --file mariadb/reset-tenant-003.sql
```

```bash
# from course7-module-06/<engine>
schemaquench --ConfigFile:quench.settings.after.json --report:./out/deploy-summary --BottleneckThresholdMs=800
```

Exit `0`, `outcome: "Success"`, empty `failures[]`, and `objectChanges` now shows only what this second run changed — the structure already converged, so the counts are near-empty, and the view is not re-run either. Each tenant logs:

```
Unchanged, not re-run: .\after\Templates\Main\Views\vw_ActiveProducts.sql
```

and the view moves from `scriptsRan` to `scriptsUnchanged` (`Unchanged (object scripts)` in the Markdown). The run finished, so `deploy-summary.md` has a `## Changes` section again, and it names only the two objects the failed run never reached:

```text
## Changes (2)
### localhost,11433 / fleet_tenant_003
- index `[dbo].[Customer].[UQ_Customer_Email]` created
- constraint `[dbo].[ShipmentEvent].[PK_ShipmentEvent]` created
```

That contrast — a busy first run, a quiet idempotent second — is the audit telling the truth about what each run actually did.

## Step 7: Do it on PostgreSQL, MySQL, and MariaDB

Same steps in `postgres/`, `mysql/`, and `mariadb/`. The report shape is identical; only the dialect in the names and errors changes. The drift and reset lines in Steps 3 and 6 already carry each engine's own file. Run the `after` deploy from that engine's folder with the same `--report` switch, and read its `objectChanges`. The counts move a little per engine — the phase where the failing tenant dies, and how each engine orders its object-script slot, shift a bucket or two — which is exactly the point: every run's summary is that run's own certified record, not a fixed script.

## Cleanup

The report and artifacts live under each engine folder — remove them when you're done:

```bash
# from course7-module-06
rm -rf sqlserver/out sqlserver/artifacts
rm -rf postgres/out postgres/artifacts
rm -rf mysql/out mysql/artifacts
rm -rf mariadb/out mariadb/artifacts
```

To return the fleet to a clean slate for another module, re-run [`../course7-setup`](../course7-setup) after dropping the tenant databases, or deploy the `baseline/` package again.

## The principle

`Failures.log` names who broke and where — one incident, read by eye. The Deployment Summary Report names *everything*, once, as data: every target's outcome, every slot's time, every failure, and every verified change to your schema, with an honest line between what SchemaSmith confirmed against the engine and what it merely ran. Read the outcome, then the counts, then let a gap in the counts walk you straight to the target that needs a closer look.
