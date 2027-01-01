# Deployment Summary Report

One command fans out across dozens of tenants, and one of them comes back red. Which target? Which phase? Was it the migration script or a modified table? Did the whole run drag because a single database took ninety seconds in one slot? Scrolling an interleaved progress log for those answers is slow work. The Deployment Summary Report is the machine-readable receipt for the run — every target, every timing, every failure, and every verified object change, in one structured file you can read, diff, or feed to a dashboard.

Every quench writes one. You don't ask for it, you don't switch it on — it lands next to your logs on success, on partial failure, and even when the run hard-aborts. When you need to know what a deployment actually *did*, this is the first file to open.

---

## What SchemaQuench writes

The report is two files carrying the same run, in two shapes: a `Summary.json` for machines and a `Summary.md` for humans. Both are produced from the identical in-memory model, so they never disagree — the JSON is the contract, the Markdown is the same facts rendered to read at a glance.

By default both land in the log directory alongside the run's other logs:

```text
SchemaQuench - Summary.json
SchemaQuench - Summary.md
```

When another run is using the same log directory at that moment, this run's process id goes before the extension (`SchemaQuench - Summary.12345.json`), and the `Deployment summary written:` line prints the path. See [Two runs can share a log directory](configuration.md#log-files).

They're archived with the rest of the logs when a run finishes, so a report travels with the progress log, the errors log, and the failure roll-up it describes — one bundle per run, nothing to collect separately.

> **Note:** The report is strictly best-effort. Writing it is wrapped so that a failure to assemble or serialize the summary can never disrupt the run's real logging, exit code, or control flow — a broken report never breaks a deployment. If it can't be written, you get a one-line warning in the progress log and the run proceeds exactly as it would have.

> **Emitted on every exit path.** Success, partial failure, and every hard-abort site funnel through the same writer, and it's idempotent — an aborting run writes the report once on its way out. A run that died is exactly the run whose report you most want to read, so the report is there for it.

## Redirecting the report

The default location keeps the report with its logs, which is what you want most of the time. But CI pipelines often want the summary at a known path — a build artifact to publish, a file a later step parses — independent of wherever the logs happen to rotate. The `--report` switch pins both files wherever you name them.

```bash
SchemaQuench --report:./artifacts/deploy-summary
```

That writes `./artifacts/deploy-summary.json` and `./artifacts/deploy-summary.md`. You give the path *without* an extension; SchemaQuench appends `.json` and `.md` to the base you provide. Omit the switch and both files fall back to `SchemaQuench - Summary.json` / `.md` in the log directory.

Attach the value with `:` or `=`, as with every other SchemaSmith switch — **not** with a space. A space-separated `--report ./artifacts/deploy-summary` leaves the switch with no value and the path standing alone as an argument the tool will never read, so the run stops before anything connects: `Not recognized: ./artifacts/deploy-summary. Nothing was run.`, exit `2`. See [CLI Switch Format](configuration.md#cli-switch-format).

## Tuning bottleneck detection

A big fan-out has a long tail. Most targets finish in a second or two; a handful crawl. The report's `bottlenecks` list exists to surface exactly those outliers — the individual slot-on-a-target measurements that ran long enough to be worth a look — without you scanning every timing by hand. The cutoff is one setting.

`BottleneckThresholdMs` sets the millisecond bar an individual slot measurement must *exceed* to be listed as a bottleneck. The default is `30000` (30 seconds). Lower it to catch smaller stalls on a fast fleet; raise it on a heavy release where a minute per slot is normal and you only care about the true stragglers.

```bash
SchemaQuench --BottleneckThresholdMs=10000
```

Set it in the settings file (`"BottleneckThresholdMs": 10000`), as an environment variable (`SmithySettings_BottleneckThresholdMs=10000`), or on the command line as above. It only governs which measurements appear in `timing.bottlenecks` — every slot is still timed and rolled up in `bySlot` and `byDatabase` regardless of the threshold.

## Reading Summary.json

The JSON is the frozen contract: camelCase keys, enum values as their names, indented for reading. Here it is end to end for a small two-tenant run, annotated — the field tables below the example define every key.

```jsonc
{
  "schemaVersion": "1.5",           // contract version of this report shape
  "tool": "SchemaQuench",
  "toolVersion": "2.8.0.0",
  "run": {
    "product": "Northwind",
    "platform": "SqlServer",        // SqlServer | PostgreSQL | MySQL | MariaDb
    "startedUtc": "2026-07-09T14:03:11.204Z",
    "finishedUtc": "2026-07-09T14:03:47.881Z",
    "durationMs": 36677,            // run wall-clock
    "mode": "Quench",               // Quench | WhatIf | Drift
    "outcome": "Incomplete",        // Success | Incomplete | PartialFailure | Aborted
    "exitCode": 1,                  // 1 because unsupportedDowngrade below is populated
    "resumedFromCheckpoint": false,

    "driftTier": null,              // 0, 1 or 2 on a Drift run; null otherwise
    "tableScope": null,             // a preview limited by Target:Tables: the tables it checked
    "settings": { "commandTimeoutSeconds": 0, "lockTimeoutSeconds": 10, "contentionRetryAttempts": 20 },
    "id": "5d2c1a0e-7f3b-4a55-9a0c-1c2f6f0e8b11",   // this run; the progress log's "Run <id>" line too
    "label": "2026.11.3",           // RunLabel, when the pipeline supplies one
    "resumesRunId": null,           // on a --ResumeQuench run, the run whose checkpoint it took up
    "package": { "contentHash": "sha256:9b1f…", "fileCount": 412 },
    "source": { "repository": "acme/northwind-db", "commit": "4f2a9c1e…", "branch": "main", "from": "ci" },
    "ci": {
      "provider": "GitHubActions", "pipeline": "Deploy production", "runId": "9912345678", "runAttempt": "1",
      "url": "https://github.com/acme/northwind-db/actions/runs/9912345678", "actor": "octocat", "environment": "production"
    },
    "host": { "machine": "BUILD01", "user": "svc-deploy" }
  },
  "targets": [
    {
      "server": "primary",
      "database": "TenantA",
      "schema": "sales",            // null when the target has no schema
      "template": "Tenant",
      "outcome": "Success",         // Success | Incomplete | Failed | Skipped
      "durationMs": 14820,
      "databaseSource": "DatabaseIdentificationScript",
      "schemaSource": "TemplateTargets:Tenant:Schemas",
      "connectedAs": "deploy_user",  // the login the engine saw
      "engine": {                   // null when the target ended before its version was read
        "version": "16.0.4135.4",
        "versionComparable": 16,
        "patchComparable": null,
        "edition": "Enterprise",
        "editionText": "Enterprise Edition: Core-based Licensing (64-bit)",
        "compatibilityLevel": 160
      },
      "slots": [
        { "slot": "ModifiedTables", "durationMs": 9120, "scriptsRun": 3 },
        { "slot": "ObjectScripts",  "durationMs": 4110, "scriptsRun": 12 }
      ]
    }
  ],
  "migrationScripts": [
    {
      "path": "MigrationScripts/0007-backfill-region.sql",
      "slot": "MigrationScripts",
      "template": "Tenant",
      "schema": "sales",
      "server": "primary",
      "database": "TenantA",
      "outcome": "Ran"             // "Ran", or "Skipped" when it raised SHOULD NOT APPLY
    }
  ],
  "timing": {
    "totalMs": 36677,
    "bySlot": [
      { "slot": "ModifiedTables", "totalMs": 18240, "targetCount": 2 }
    ],
    "byDatabase": [
      { "database": "TenantA", "totalMs": 14820 }
    ],
    "bottlenecks": [
      { "scope": "[primary].[TenantA] [Schema: sales]", "slot": "ModifiedTables", "durationMs": 31210 }
    ]
  },
  "failures": [],                   // one entry per failed scope; empty on a clean run
  "lockWaits": [                    // statements that waited on another session's lock and were tried again
    { "target": "[primary].[TenantA]", "step": "ModifiedTables", "attempts": 2, "waitedMs": 10240, "outcome": "succeeded" }
  ],
  "whatIf": null,                   // populated only for a WhatIf-mode run
  "objectChanges": {
    "instrumented": true,
    "created":  { "tables": 1, "columns": 2, "indexes": 4, "constraints": 2, "foreignKeys": 1, "procedures": 0, "views": 0, "functions": 0 },
    "modified": { "tables": 1, "columns": 3 },
    "dropped":  { "tables": 0, "columns": 0, "indexes": 1, "constraints": 0, "foreignKeys": 0, "other": 0 },
    "scriptsRan": 12,
    "scriptsUnchanged": 3,          // object scripts left alone because nothing changed since their last apply
    "details": [
      { "objectType": "table",     "objectName": "[sales].[Orders]",            "action": "created",  "server": "db01", "database": "Shop" },
      { "objectType": "column",    "objectName": "[sales].[Orders].[Region]",     "action": "modified", "server": "db01", "database": "Shop" },
      { "objectType": "index",     "objectName": "[sales].[Orders].[IX_Region]",  "action": "dropped",  "server": "db01", "database": "Shop" },
      { "objectType": "procedure", "objectName": "Templates/Main/Procedures/GetOrders.sql", "action": "ran", "server": "db01", "database": "Shop" },
      { "objectType": "ServerSetting", "objectName": "Configuration cost threshold for parallelism", "action": "changed", "server": "db01" }
    ]
  },
  "preventDrop": null,              // null unless the environment's PreventDrop is on -- its own section below
  "unsupportedDowngrade": {         // null unless a feature was degraded for the target version
    "downgrades": [
      { "feature": "expression statistics (PG14)", "objectName": "public.metric.ST_metric_expr", "server": "pg13", "database": "Metrics" }
    ]
  },
  "destructive": {                  // null unless a change removed data -- its own section below
    "policy": "warn",
    "changes": [
      { "kind": "typeChange", "objectName": "sales.Orders.Region", "detail": "nvarchar(100) -> nvarchar(50)",
        "server": "db01", "database": "Shop", "estimatedRows": 18250, "rowSource": "catalog",
        "accepted": true, "outcome": "applied" }
    ]
  },
  "drift": null,                    // populated only for a Drift-mode run
  "settingOutcomes": {              // null when the package declares no settings, or every setting matched
    "server": { "changed": 1, "pendingRestart": 0, "drift": 0, "fixFailed": 0, "unfixable": 0, "wouldChange": 0 },
    "database": null                // null for a scope with nothing reported
  }
}
```

### Validating a summary

The report's shape is published as a JSON Schema (draft-07), one file per schema version: [`deployment-summary-1.5.schema.json`](schemas/deployment-summary-1.5.schema.json). A released version's file never changes; a change to the shape is a new version and a new file. Each object lists every property it may carry, so a summary with a key the schema does not know fails validation. To get the schema for the exact SchemaQuench you run, with no repository and no settings file:

```bash
SchemaQuench --WriteSummarySchema:deployment-summary.schema.json
```

Pick the file by the summary's `schemaVersion`.

### Top-level fields

| Key | Meaning |
| --- | --- |
| `schemaVersion` | Contract version of the report shape — currently `"1.5"`. |
| `tool` | Always `"SchemaQuench"`. |
| `toolVersion` | The CLI version that wrote the report — the same string `--version` prints. |
| `run` | Run-level facts: product, platform, timing, mode, outcome. |
| `targets` | One entry per `(server, database, schema)` target the run touched. |
| `migrationScripts` | One entry per migration script that ran. |
| `timing` | Aggregate timing plus the bottleneck outliers. |
| `failures` | One entry per failed scope — the same content as the failure roll-up log. |
| `lockWaits` | Each statement that had to wait on another session's lock, or lost a deadlock, and was tried again — its own section below. Empty when nothing waited. |
| `destructive` | Each table or column the run dropped, or refused to drop, because the package no longer declares it, and each PostgreSQL policy it does not declare — its own section below. `null` when there were none. Schema version 1.3 added it. |
| `settingOutcomes` | What the [server and database settings](schema-packages.md#server-and-database-settings) steps reported, counted per scope: `server` and `database`, each with `changed`, `pendingRestart`, `drift`, `fixFailed`, `unfixable` and `wouldChange` (`null` for a scope with nothing reported). `null` when the package declares no settings, or every setting matched. Schema version 1.3 added it. |

| `drift` | A [drift check](schemaquench.md#drift-checks)'s verdict: whether any target has drifted, what counted, and each target's status and changes -- its own section below. `null` unless the run was `Drift` mode. Schema version 1.3 added it. |
| `whatIf` | The would-apply / would-skip / would-deliver plan; `null` unless the run was `WhatIf` or `Drift` mode. |
| `objectChanges` | Verified DDL changes and object-script runs — its own section below. |
| `preventDrop` | The no-drop protection manifest: what the run would have dropped by absence and withheld — its own section below. `null` unless the environment's `PreventDrop` is on. |
| `unsupportedDowngrade` | Features the package declared that the target version couldn't take, emitted in a degraded form and recorded — its own section below. `null` when nothing was degraded. |

### `run`

| Key | Meaning |
| --- | --- |
| `product` | The product name from `Product.json`. |
| `platform` | `SqlServer`, `PostgreSQL`, `MySQL`, or `MariaDb`. |
| `startedUtc` / `finishedUtc` | Run start and end, UTC. |
| `durationMs` | Wall-clock milliseconds for the whole run. |
| `mode` | `Quench` (a real deploy), `WhatIf` (a dry run) or `Drift` (a [drift check](schemaquench.md#drift-checks)). A `--Validate` run writes no report: it exits with its findings before a deployment starts. |
| `outcome` | `Success`; `Incomplete` (every target finished, but a feature was downgraded on a target that lacks it -- see `unsupportedDowngrade` -- exit code `1`); `PartialFailure` (some targets failed, others succeeded); or `Aborted`. It describes the targets: a warning that `--ExitNonZeroOnWarning` counts shows only in `exitCode`, so `Success` can stand beside `1`. |
| `exitCode` | The process exit code the run returned. |
| `resumedFromCheckpoint` | `true` when the run resumed a prior interrupted deployment. |
| `driftTier` | On a `Drift` run, how it read the targets: `0` against the helpers already there, `1` in a rolled-back transaction, `2` through a helper database. `null` otherwise. Schema version 1.3 added it. |
| `tableScope` | On a `WhatIf` or `Drift` run limited by [`Target:Tables`](schemaquench.md#checking-some-tables), the tables it checked, as `Schema.Name` the way the package declares them (`{{SchemaName}}.Name` for a schema template's table; a name holding a dot, comma, space or quote keeps the engine's quotes, as in `dbo.[odd.name]`). Such a run checks those tables only, and no script, view, type, data or other table, so a clean result says nothing about the rest of the template. On a run refused for an entry that names no table, the entries as given. `null` on a run that checked every table. `Summary.md` says `Scoped to N table(s)`. |
| `settings` | The limits the run used: `commandTimeoutSeconds` (`0` = none), `lockTimeoutSeconds` (`null` = the engine's own wait) and `contentionRetryAttempts`. See [Timeouts and contention](configuration.md#timeouts-and-contention). Schema version 1.3 added it. |
| `id` | A new id for every run. The progress log says `Run <id>` just after `Begin Quench`, every checkpoint the run saves carries it, and so does each row the run writes in a target's [deployment record](schemaquench.md#deployment-record). Schema version 1.4 added it, with the rest of the run identity below. |
| `label` | Free text the pipeline supplied as `RunLabel`: a release number, a ticket. `null` when none was. |
| `resumesRunId` | On a `--ResumeQuench` run, the `id` of the run whose checkpoint it took up. `null` otherwise, and for a checkpoint written before 1.4. |
| `package` | `contentHash` (`sha256:` and 64 hex digits) and `fileCount`: the package's identity, the same for a Windows and a Linux checkout and for a folder and its zip. See [Run identity](#run-identity). `null` when the package could not be hashed. |
| `source` | `repository`, `commit` and `branch` the package came from, and `from`: whether the commit came from a `setting`, the `ci` system or the package's own `git` repository. `null` when none was found. |
| `ci` | The pipeline run: `provider` (`GitHubActions`, `AzureDevOps`, `GitLab`, `Jenkins`, or `Other` when only settings supplied it), `pipeline`, `runId`, `runAttempt`, `url`, `actor` and `environment`. `null` when the run was not under a recognised CI system and no setting supplied it. |
| `host` | `machine` and `user` of the process that ran, with the user's domain where it has one. Names only, never a credential. Not printed in `Summary.md`, which is the file that gets pasted into tickets. |

### Run identity

The run identity ties a summary found in an artifact store to the package and the pipeline run that produced it.

**The package's content.** `package.contentHash` covers every file under the product folder, taken in order of its path, with Windows line ends read as Unix ones. Directories whose names start with `.` (`.git`, `.json-schemas`), `.sqlerror` files and a log directory inside the package are left out, since the tools and editors write those. A package deployed from a zip hashes the same as its folder. Two targets with the same hash received the same package, even where there is no commit to compare, as with a package deployed from a build artifact.

**Where the source comes from.** Each of `repository`, `commit` and `branch` is taken from the first of these that has it: a `Run*` setting, the CI system's environment, then the package's own repository (read from the files under `.git`, worktrees included; no `git` executable is run).

**Recognised CI systems.** Detected from the variables each one sets for every job:

| Provider | Recognised by | Run id (attempt) | Environment |
| --- | --- | --- | --- |
| `GitHubActions` | `GITHUB_ACTIONS=true` | `GITHUB_RUN_ID` (`GITHUB_RUN_ATTEMPT`) | none; set `RunEnvironment` |
| `AzureDevOps` | `TF_BUILD=True` | `BUILD_BUILDID` (`SYSTEM_JOBATTEMPT`) | `ENVIRONMENT_NAME` in a deployment job, else `RELEASE_ENVIRONMENTNAME` |
| `GitLab` | `GITLAB_CI=true` | `CI_PIPELINE_ID` | `CI_ENVIRONMENT_NAME` |
| `Jenkins` | `JENKINS_URL` or `JENKINS_HOME` | `BUILD_NUMBER` | none; set `RunEnvironment` |

Octopus Deploy does not put its variables in the environment, so pass them as settings: see [Run identity settings](configuration.md#run-identity-settings).

### `targets[]`

| Key | Meaning |
| --- | --- |
| `server` / `database` / `schema` | The target's coordinates; `schema` is `null` when the target has no schema. |
| `template` | The template that produced this target. |
| `outcome` | `Success`, `Incomplete`, `Failed`, or `Skipped`. A target is `Incomplete` when it finished but a feature was downgraded on it, or something its run needed could not be checked (a `notChecked` row); the run then exits `1`, and its [deployment record](schemaquench.md#deployment-record) says `Incomplete` too. A target is `Skipped` when a `TemplateTargets` database or schema does not exist and `CreateIfMissing` is `false`, or when the database is read-only and its template sets `SkipIfReadOnly`. |
| `durationMs` | Milliseconds spent on this target. |
| `slots[]` | Per-slot timing for this target: `slot`, `durationMs`, `scriptsRun`. |
| `connectedAs` | The login the engine reported for this target's session: `ORIGINAL_LOGIN()` on SQL Server, `session_user` on PostgreSQL, `USER()` without its host on MySQL and MariaDB. Asked of the engine, not read from the settings file, so it names the real identity under Windows authentication or a cloud identity too. A name, never a credential. `null` when it could not be read. Schema version 1.4 added it. |
| `port` | The port the connection used when `Target:Port` supplied it, apart from `server`; `null` when no port was set, or when a SQL Server `server` names its own (`db01,1434`). Two servers on one host differ only here. Schema version 1.4 added it. |
| `engine` | The engine as the target reported it, in the table below. Always written; `null` when the target ended before its version was read (a connection failure, or a missing database or schema it skipped). Schema version 1.4 added it. |
| `databaseSource` / `schemaSource` | Where each axis of this target came from — the discovery script, or a `TemplateTargets` override naming the template and key. This is the run's source-disclosure audit trail: it answers "was this tenant selected by the script, or overridden in config?" per target. A regular template has no schema axis, so its targets carry `schemaSource: "(regular template)"` -- which is every target on MySQL and MariaDB, where schema templates do not apply. Empty on a run with no source information recorded. |

#### `targets[].engine`

Every key is always written, `null` where the engine has no such thing or did not say.

| Key | Meaning |
| --- | --- |
| `version` | The engine's own version text: `SERVERPROPERTY('ProductVersion')` on SQL Server (`16.0.4135.4`), `VERSION()` on MySQL and MariaDB (`8.0.46`, `11.4.13-MariaDB`), and the first word of `server_version` on PostgreSQL (`16.4`). For people. |
| `versionComparable` | The number SchemaSmith compares versions with, and the one to join on: the major on SQL Server and PostgreSQL (`16`), `major*100+minor` on MySQL and MariaDB (`800`, `1104`). It is what a feature's minimum version on the [Engine Version Compatibility](engine-compatibility.md) page is compared against. |
| `patchComparable` | `major*10000+minor*100+patch` on MySQL and MariaDB (`80046`), for the features that turn on a patch release. `null` on SQL Server and PostgreSQL. |
| `edition` | The edition as one word. SQL Server: `Enterprise`, `Developer`, `Evaluation`, `Standard`, `Web`, `Express`, `AzureSqlDatabase` or `ManagedInstance`, from `SERVERPROPERTY('EngineEdition')` and `SERVERPROPERTY('Edition')`. MySQL: `Community` or `Enterprise`, from `@@version_comment`, and `null` when it names neither (a cloud or vendor build). `null` on PostgreSQL and MariaDB, which have no editions to name. |
| `editionText` | The engine's own words: `SERVERPROPERTY('Edition')` on SQL Server (`Developer Edition (64-bit)`, `SQL Azure`), `@@version_comment` on MySQL and MariaDB (`MySQL Community Server - GPL`). `null` on PostgreSQL. |
| `compatibilityLevel` | The SQL Server database's compatibility level (`160`). `null` on the other engines. |

The edition is read once per server, not once per target. Under **Targets** in `Summary.md`, one `Engine:` line per distinct engine counts the targets on it: `Engine: SQL Server 16.0.4135.4 Standard, compatibility 150: 48 targets`.

### `migrationScripts[]`

| Key | Meaning |
| --- | --- |
| `path` | Package-relative path of the migration script. |
| `slot` | The slot it ran in. |
| `template` / `schema` / `server` / `database` | Where it ran; `schema` and `database` are `null` when not applicable. |
| `outcome` | `"Ran"`, or `"Skipped"` when the script raised the `SHOULD NOT APPLY` sentinel. Either way it is recorded as done and not run again; the Markdown marks a skipped one. A script appears here only when it was run this time. |

**Applied before the failure.** Nothing a failed run applied is rolled back, so the Markdown of a failed or aborted run
adds an "Applied Before The Failure" section: every migration script that ran, every object script that ran, and every
table whose data was delivered before the run stopped, under a heading for each server and database (and schema, for a
schema template) it reached, so a fleet run shows what each target had applied. `--ResumeQuench` continues from there.
The JSON carries the same facts in `migrationScripts[]` and `objectChanges.details[]`.

### `timing`

| Key | Meaning |
| --- | --- |
| `totalMs` | Run wall-clock, matching `run.durationMs`. |
| `bySlot[]` | Per-slot rollup across all targets: `slot`, `totalMs`, `targetCount`. |
| `byDatabase[]` | Per-database rollup: `database`, `totalMs`. |
| `bottlenecks[]` | Individual slot-on-a-target measurements exceeding `BottleneckThresholdMs`: `scope`, `slot`, `durationMs`. |

### `failures[]`

Empty on a clean run. Each entry mirrors the failure triage roll-up exactly — same content, same backup directory, no new exposure.

| Key | Meaning |
| --- | --- |
| `phase` | The phase the failure occurred in. |
| `scopeKey` | The failed scope — a tenant, a per-server script, or a product-level phase. |
| `error` | The engine's error text for the failure. |
| `contextTail[]` | The captured tail of log lines leading up to the failure. |
| `artifactPath` | Path to the resolved-SQL artifact for the failed scope, when one was written. |
| `kind` | `lockTimeout` (it gave up waiting for another session's lock), `commandTimeout` (a command ran past `Target:CommandTimeoutSeconds`), `deployLocked` (another deploy of the same product held the target; see [Overlapping Deploys](schemaquench.md#overlapping-deploys)), `destructive` (a step was refused under `Target:DestructiveChangePolicy` `fail` because it would drop or alter data not named in `Target:AcceptDestructive`, or a `WhatIf` run found that a deploy would be; see [DestructiveChangePolicy](configuration.md#destructivechangepolicy)) or `other`, which is also what a `WhatIf` run ends with when it found another refusal, a `wouldRefuse` row in [`details[]`](#details). A timeout's `error` names the setting, the step and the attempts. Schema version 1.3 added it. |

### `lockWaits[]`

One entry per statement that waited on another session -- it timed out waiting for a lock, or lost a deadlock -- and was
tried again. A statement that ran first time is not listed. Only SchemaSmith's own convergence steps and the kindle are
retried; a script or a data delivery that hits a lock timeout fails at once and appears under `failures[]` instead.

| Key | Meaning |
| --- | --- |
| `target` | The target, as `[server].[database]` (and `[schema]` for a schema template). |
| `step` | The deploy step the statement belonged to, such as `ModifiedTables`. |
| `attempts` | How many times it ran, the last one included. |
| `waitedMs` | Milliseconds from its first attempt to its last. |
| `outcome` | `succeeded`, or `failed` when it ran out of `Target:ContentionRetryAttempts`. |

### `destructive`

The data a run removed, or would have, and what [`DestructiveChangePolicy`](configuration.md#destructivechangepolicy)
did about it. `policy` is the run's policy; `changes[]` has one entry per change per target:

| Key | Meaning |
| --- | --- |
| `kind` | `tableDrop`, `columnDrop`, `policyDrop` (a PostgreSQL row-level security policy), `typeChange` (a type change that rounds or cuts values), or `columnReplaced` (dropped and added again for a generated-status change). |
| `objectName` | `schema.table`, `schema.table.column` or `schema.table.policy` (the database for the schema on MySQL and MariaDB). |
| `detail` | For `typeChange` and `columnReplaced`, the change as `live -> declared` (`generated` or `computed` standing for an expression). For a column's drop under `fail`, the indexes, keys, check constraints and statistics that go with it and that the package does not declare, such as `foreign key dbo.Lines.fk_code, index dbo.Orders.ux_code` (400 characters at most; a longer list ends in `...`). For a table handed to a drop hook, the hook. Otherwise `null`. |
| `server` / `database` | The target. |
| `estimatedRows` | The table's rows from the catalog; `null` when the catalog does not know, and for a policy. |
| `rowSource` | `catalog`, or `unknown` when `estimatedRows` is `null`. |
| `accepted` | `true` when `Target:AcceptDestructive` named it. |
| `outcome` | `applied`, `refused` (under `fail`, the step stopped before it) or `notApplied` (named in `Target:AcceptDestructive`, but another change in the same step was refused, so the step made none of them; or any drop of a table or column that is still there after the step failed), or `unknown` (the step failed, and the database cannot tell whether the change was made: look at the table or column yourself). A `WhatIf` run says `wouldApply`, `wouldRefuse` or `wouldNotApply` for the first three. |

A destructive change is not counted again in `objectChanges`: the drop itself is there as it always was, and this
section says that it removed data.

### `drift`

`null` except on a `Drift` run, where it holds the verdict. `drifted` is the answer -- the exit code is `5` when it is
`true` and nothing failed -- and `failOn` is what counted (`--DriftFailOn`, or the default `create`, `modify`, `drop`:
every type but `migrations`; until 2026.12.0 the default was written with `modules` after them). Schema version 1.3 added it.

| Key | Meaning |
| --- | --- |
| `targets[]` | One per target: `server`, `database`, `schema`, `template`, `status` (`drifted`, `clean`, `unverifiable` -- nothing counted, but an object script cannot be compared, a check the preview needed could not be made (a `notChecked` row), or the target was skipped because its `TemplateTargets` database or schema does not exist -- or `failed`), `counted`, `plan` and `changes[]`, each counted change with its `objectType`, `objectName` and `action` (`create`, `modify` or `drop`), and for an object script (`modules`) its `reason`. |
| `planGroups[]` | Targets of one template that need the same changes, schema name set aside: `template`, `plan`, `targets` (how many) and `sample` (one of them). |
| `pendingMigrations[]` | Run-once scripts the target has not run: reported, and counted only under `--DriftFailOn:migrations`. |
| `unverifiable[]` | Object scripts that cannot be compared, so whether they changed cannot be said, each with its `reason` (`notStamped`, `stampUnreadable`, or `notAModule` and the others that keep a script from being stamped). Never counted. |
| `extra[]` | Drops `PreventDrop` kept: a deploy would not make them, so they are not drift. |

The changes themselves are in `objectChanges` too, with their `would*` actions, as on a `WhatIf` run; `whatIf` lists the
scripts.

### `whatIf`

`null` for a real quench. On a `WhatIf`-mode run, and on a `Drift` run, it holds the plan, split three ways — and no entry carries a SQL body: a script entry carries its *path*, a `DataDelivery` entry the table's name. This block is the *script-level* plan; the engine-generated structural changes a WhatIf run would make (tables, columns, indexes, constraints, foreign keys) preview in [`objectChanges`](#objectchanges--what-actually-changed) with `would*` actions.

| Key | Meaning |
| --- | --- |
| `wouldApply[]` | Scripts the run would apply, product scripts included: `scope`, `script`, and for an object script its `reason`. |
| `wouldSkip[]` | Changes it would skip. |
| `wouldDeliver[]` | Data it would deliver: a `Table Data` script's path, or a table's `DataDelivery` as the table's name (with ` [variant]` when the delivery names one). |

### `preventDrop`

`null` unless the environment-level [`PreventDrop`](configuration.md#preventdrop) is on. When it is, the run skips the drops by absence that `PreventDrop` covers, and this block is the receipt for what it withheld, so a protected environment can see what a full deploy would remove without removing it. An index made by hand on an indexed or materialized view is not withheld when the view's definition changed (on SQL Server, also when its clustered index did): the rebuild takes it, and it is a `dropped` `index` under `objectChanges`.

```jsonc
"preventDrop": {
  "enabled": true,
  "wouldDrop": [                    // empty when protection was on but nothing was suppressed
    { "objectType": "table",  "objectName": "[sales].[LegacyOrders]" },
    { "objectType": "column", "objectName": "[sales].[Orders].[Region]" }
  ]
}
```

| Key | Meaning |
| --- | --- |
| `enabled` | Always `true` when the block is present. |
| `wouldDrop[]` | One entry per object that would have been dropped by absence and was kept: `objectType` names the kind (tables, columns, foreign keys, check and exclude constraints, statistics, indexes, full-text indexes, policies and others), `objectName` the object. Only by-absence removals are listed; a drop-and-recreate for a declared change never is. |

In `Summary.md` the same block renders under a **PreventDrop (no-drop protection)** heading, as `Protection active — no drops were suppressed this run.` or `Protection active — N drop(s) suppressed …` with one bullet per object. These suppressed drops are not `objectChanges.details[]` rows: they belong here, because nothing changed.

## objectChanges — what actually changed

Timing tells you where the run spent its seconds; `objectChanges` tells you what it *did to your schema*. This is the section a DBA reads after a release: how many tables were created, which columns were modified, what got dropped. But it draws a hard, honest line between changes SchemaSmith *verified* and scripts it merely *ran* — and understanding that line is the whole point of the section.

**Verified counts.** As SchemaSmith's quench procedures run DDL, they record each real change to a session-scoped audit that SchemaSmith drains back in-process. Those captured rows are the `created`, `modified`, and `dropped` counts — genuine, observed structural changes to tables, columns, indexes, constraints, and foreign keys. If the count says one table created and three columns modified, that is what happened, read back from the engine. Each count is of objects, per target: a table whose engine and comment both changed counts once under `modified`, and `details[]` keeps a row for each change. Before schema version 1.4 the counts were of rows.

**Under WhatIf.** A `WhatIf` run records what it *would* change with the parallel actions `wouldCreate` / `wouldModify` / `wouldDrop`, which roll into the same `created` / `modified` / `dropped` buckets — so a dry run's `objectChanges` previews the structural changes it would make rather than reporting an empty section. The counts read the same as a real run; the report's `mode` field (`WhatIf` vs `Quench`) is how you tell a preview from an applied change.

**Scripts that ran.** Object scripts — your stored procedures, views, and functions — are a different story. A script SchemaSmith runs is re-applied idempotently, so it executes whether or not its body changes anything. SchemaSmith refuses to guess. It will not tell you a procedure was "created" or "modified" when all it honestly knows is that the script *ran*. So object scripts never touch the created/modified counts. Instead they contribute to `scriptsRan` (a count) and to `details[]` rows carrying `"action": "ran"`. An object script that was *not* re-run because [nothing changed since its last apply](schemaquench.md#unchanged-object-scripts) counts under `scriptsUnchanged` instead, with a `details[]` row carrying `"action": "unchanged"` — the report says which scripts it left alone as plainly as which it ran.

> **Why "ran", not "changed".** Reporting a re-applied procedure as "modified" every time it runs would be a lie that made every report look busy. An honest report says exactly what it knows: verified structural changes as counts, idempotent re-applies as "ran". When you see `scriptsRan: 12`, twelve object scripts executed — the report is not claiming twelve objects changed.

### The count buckets

| Bucket | Object types counted |
| --- | --- |
| `created` | `tables`, `columns` (columns added to an already-existing table — a new table's own columns count under that table's creation, not here), `indexes` (XML and full-text indexes included), `constraints`, `foreignKeys`, plus `procedures` / `views` / `functions` fields that stay `0` by design (object scripts don't count as created). |
| `modified` | `tables`, `columns`. |
| `dropped` | `tables`, `columns` (columns dropped from a table that stays — a dropped table's columns go with it, not here; schema version 1.3 added it), `indexes` (XML and full-text indexes included), `constraints`, `foreignKeys`, and `other`: every dropped object of a type with no count of its own, such as an event, an indexed view or a statistic (schema version 1.5 added it). `details[]` names each one. |
| `scriptsRan` | Total object scripts that ran this run. |
| `scriptsUnchanged` | Total object scripts left alone because their text and the module the server renders are both as they were after the last apply. |

### `details[]`

Where the counts are the summary, `details[]` is the itemized list — one row per recorded change or run, each with `objectType`, `objectName`, and `action`. The actions you'll see are `created`, `modified`, `dropped`, `renamed`, `ran` and `unchanged` on a real quench — plus `rebuilt` on a `table` that [`RebuildPolicy`](configuration.md#rebuildpolicy) replaced wholesale, `reapplied` on an object whose permissions were put back after it was dropped and re-created (a rebuilt table, an indexed or materialized view, a re-created module; see [Preserved Permissions](schemaquench.md#preserved-permissions)), and `resigned` on a SQL Server module signed again after its script ran ([Signed Modules](schemaquench.md#signed-modules)) — and their `wouldCreate` / `wouldModify` / `wouldDrop` / `wouldRename` / `wouldRebuild` / `wouldReapply` / `wouldResign` previews on a `WhatIf` run (an `unchanged` script is `unchanged` under `WhatIf` too, since the probe is read-only). A `WhatIf` run on MariaDB or MySQL 5.7 can also record `notChecked` on `foreign keys` for a table another session's DDL held: without `PROCESS` the preview could not read whether that table has a key the change depends on, so the run ends `Incomplete` (exit code `1`) rather than clean. A deploy, or a `WhatIf` or drift run, records `waiting` on a `foreignKey` that another deploy set aside while rebuilding a table or writing table data and is still running to put back (SQL Server and PostgreSQL), with `reason` `setAsideByARunningDeploy`: it is not a change this run made or would make, so it is not counted, is not drift, and leaves the exit code as it was. A deploy that could not read SchemaSmith's change audit records `notChecked` on `change audit` (the database as `objectName`): whether a feature the target lacks was downgraded is unknown, so it ends `Incomplete` too. A `WhatIf` run records `wouldRefuse` for a change the deploy would refuse whatever the stored rows are, with `reason` saying why; it is not counted, the rest of the plan is listed with it, and the target fails (see [What WhatIf does and does not show](schemaquench.md#what-whatif-does-and-does-not-show)). It records `wouldFail`, also with a `reason`, for a change that would fail over the rows stored now: a row with no match for a foreign key that the deploy changes or sets aside, or, on SQL Server, a row that a unique index, foreign key, check or `NOT NULL` would refuse on a column whose change takes its key off or runs online. A data delivery or a merge script gets one for a row that matches several different rows, for a deleted row that is still referenced and, in a script, for a character its column lacks. A unique index, foreign key or check that is new, and any other column made `NOT NULL`, get no such row (see [What WhatIf does and does not show](schemaquench.md#what-whatif-does-and-does-not-show)). `wouldFail` is a warning, as in the log: it is not counted, and it leaves the exit code as it was, because a script of the same package may correct the rows first.

A `renamed` or `wouldRename` row is a table or column renamed through `OldName`, or an index or key that SchemaSmith renamed in place rather than dropping and creating it again: `objectName` is the new name and `from` the old one, spelled the same way. A table or column rename counts under `modified`; an index or key rename is listed in `details[]` only. A `WhatIf` run plans the rest of the deploy as it would run after the rename: a change to the renamed object, or to an index or key on a renamed table or column, is listed under the new name, and the old name is not listed as dropped.

**objectName spelling.** A table, column, index, key or other object is named as a package names it, in every section of the summary and of the drift report: every part bracketed on SQL Server (`[sales].[Orders].[IX_Region]`), no part quoted on PostgreSQL (`sales.orders.ix_region`), and no part quoted and no database on MySQL and MariaDB (`Orders.IX_Region`), since the row's `database` names it. A column's unnamed check or default constraint is named after its column, with ` (check)` or ` (default)` after the name (`[sales].[Orders].[Qty] (check)`), and a temporal table's retention change after its table, with ` (retention)`. An object script is named by its file. The one exception is a destructive change, which is named as `AcceptDestructive` takes it (the database first on MySQL and MariaDB).

`details[]` also carries object types that have no dedicated count bucket. The verified-change audit records more kinds of object than the count fields cover, and those surface here rather than being dropped. The five counted types (`table`, `column`, `index`, `constraint`, `foreignKey`) appear on every engine; the rest are listed here with the engines that write them. `xmlIndex` and `fullTextIndex` keep their own type here and count under `indexes`.

**On every engine**

- **`procedure`**, **`view`**, **`function`** and **`objectScript`** — an object script that `ran` or was left `unchanged`, typed by its folder: `Procedures`, `StoredProcedures` or `Procs`; `Views`; `Functions` or `Funcs`. A script in any other folder is `objectScript`. Its `objectName` is the script's path inside the package, such as `Templates/Main/Procedures/GetOrders.sql`, wherever the package sits on the machine that ran it; the `whatIf` and `drift` blocks name scripts the same way.
- **`dataDelivery`** — a table's `DataDelivery` that ran (`delivered`), or under `WhatIf` would run (`wouldDeliver`). The name is the table's, with ` [variant]` when the delivery names one.
- **`database`** and **`schema`** — a database or schema created because its `TemplateTargets` entry or template sets `CreateIfMissing` (`created`, or `wouldCreate` under `WhatIf`).
- **`ServerSetting`** and **`DatabaseSetting`** — a declared [server or database setting](schema-packages.md#server-and-database-settings) that differed, named `Kind Name` (such as `Option RECOVERY`): `changed`, `pendingRestart` (set, waiting for a restart), `drift` (reported, not fixed), `fixFailed`, `unfixable`, or `wouldChange` under `WhatIf`. A matching setting has no row. The `settingOutcomes` block counts them per scope.
- **`constraint`** — a counted type, noted here for what it covers: check constraints on every engine, primary and unique keys on SQL Server and PostgreSQL (MySQL and MariaDB record a key as `index`), and exclude constraints on PostgreSQL.
- **`trigger`** and **`event`**, with `table`, `view`, `function` and `procedure` — the type on a `reapplied` or `resigned` row is the kind of object whose permissions or signature were put back. An indexed view is `view` there, and a PostgreSQL materialized view is `matview`.

**SQL Server**

- **`statistic`** — a statistics object created or dropped. A changed one is dropped and created again, so it has a row for each.
- **`xmlIndex`** — an XML index created, dropped or renamed, counted under `indexes` like any index. A changed one is dropped and created again, so it has a row for each.
- **`fullTextIndex`** — a full-text index created or dropped, counted under `indexes`.
- **`sequence`** — a declared sequence created or modified.
- **`indexedView`** — an indexed view created, modified or dropped. An index the package does not declare that the deploy drops from one, or that goes because the view or its clustered index is rebuilt, is an `index` row too.
- **`edgeConstraint`** — an edge constraint on an edge table created or dropped.
- **`schemaBoundModule`** and **`securityPolicy`** — a schema-bound view or function, or a security policy, dropped so a column it is bound to could change ([`DropSchemaBoundDependents`](configuration.md#dropschemabounddependents)). A security policy is `created` again in the same run; a module comes back when its own script runs.
- **`view`** — besides object scripts, a ledger table's view renamed to the name the package declares (`modified`).
- **`changeDataCapture`**, **`changeTracking`** and **`temporal`** — CDC, change tracking and system versioning on a table: `created` when turned on, `dropped` when turned off, `modified` for a CDC capture-instance rotation or a change-tracking reset. Disabling CDC on a table with two capture instances records one row for each. A temporal table's retention change is `changed` (`wouldChange` under `WhatIf`), with ` (retention)` after the table's name.

**PostgreSQL**

- **`statistic`** — an extended statistics object created or dropped, or `modified` when its description or statistics target changed. A changed definition is dropped and created again, so it has a row for each.
- **`sequence`** — a sequence created or modified.
- **`policy`** — a row-level security policy created, modified or dropped.
- **`partition`** — a declared partition created.
- **`domain type`**, **`domain constraint`**, **`enum type`** and **`enum value`** — domains and enum types. An enum value the package no longer declares, or a changed value order, is recorded as `wouldDrop` / `wouldModify` even on a real run, because PostgreSQL cannot apply it without recreating the type.
- **`materialized view`** — a materialized view whose description was set or removed (`modified`). An index the package does not declare that goes because its view is rebuilt is a `dropped` `index` row.
- **`materializedView`**, **`view`** and **`rule`** — a materialized view, view or rule that reads a column the run changes, `dropped` ahead of the change.
- **`trigger`** and **`publication`** — a trigger, or a table's membership of a publication, that reads a column whose type changes: `dropped` ahead of the change and `created` again after it.

**MySQL and MariaDB**

- **`fullTextIndex`** — a full-text index created or dropped, counted under `indexes`.
- **`partition`** — a partition added to a partitioned table.
- **`event`** — a declared scheduled event created or dropped. A changed event is dropped and created again, so it has a row for each; under `WhatIf` it is one `wouldModify`.
- **`sequence`** — a sequence created or modified (MariaDB).
- **`period`** — a MariaDB application-time period added to an existing table (`created`) or dropped by `DropPeriodsRemovedFromProduct` (`dropped`), named `table.period`; `wouldCreate` / `wouldDrop` under `WhatIf`.

These appear as `details[]` rows with their real `objectType` and `action` though no count field is named for them: the ones dropped are counted under `dropped.other`, and the rest are in the detail only. PostgreSQL writes a materialized view under three spellings, as listed above, so match all three when you filter for one.

A row also carries `mode` when [`OnlineApply`](configuration.md#onlineapply) decided how the change ran: `online`, `instant` (MySQL and MariaDB), `resumable` (SQL Server), `unavailable` for the plain statement where the online one could not be used, or `notCovered` for a change OnlineApply has no form for on that engine (a check constraint or foreign key on SQL Server, a column change on PostgreSQL), which ran as written. On MySQL and MariaDB a `WhatIf` row carries no `mode`, since only the engine can say which form it accepts. A row has no `mode` key at all when nothing chose a form, so a deploy with `OnlineApply` off reports exactly what it did before the field existed (schema version 1.2 added it).

Each row also names where the change was made: `server` and `database`, plus `schema` on a schema template's iteration.
A fleet run makes the same change in many places, and these say which. Server-level rows, such as a database created
for `CreateIfMissing`, carry the server and the database they created. Schema version 1.2 added these keys too.

An object script's `ran` row carries `reason`, which says why it ran rather than being [skipped as
unchanged](schemaquench.md#unchanged-object-scripts). The same word is on a `WhatIf` run's `whatIf.wouldApply[]` entry for
an object script, and on a drift check's module rows:

| `reason` | Why the script runs |
| --- | --- |
| `missing` | The module is not on the target. |
| `scriptChanged` | The script's text differs from the text last applied. |
| `serverChanged` | The script is as last applied, but the module on the server is not: it was changed there. |
| `tableChanged` | A view over a table this run changed, created again to take the table's new shape. |
| `unresolvedToken` | `WhatIf` only: the script holds a template query token, which resolves only when a real run reaches it, so its text cannot be compared yet. |
| `notStamped` | The module is there, but no deploy has stamped the script yet, so it cannot be compared. |
| `stampUnreadable` | The script stamps could not be read (the account has no `SELECT` on SchemaSmith's `ScriptStamp` table, or the read failed), so the script cannot be compared; the run warns once with the engine's message. |
| `alwaysName` | The script's name ends in `[ALWAYS]`. |
| `alwaysRunComment` | The script carries a `-- SchemaSmith: AlwaysRun` comment. |
| `notAModule` | The script creates no single module SchemaQuench can name, or its folder is declared without an `ObjectType`. |
| `skipUnchangedOff` | `SkipUnchangedObjects` is turned off. |
| `runScriptsTwice` | The run uses `RunScriptsTwice`. |
| `dependencyDropped` | The run dropped the module to change one it depends on, and created it again. |
| `setAsideByARunningDeploy` | On a `foreignKey`'s `waiting` row: a foreign key another deploy set aside while it rebuilt a table or wrote table data, and that deploy is still running: it puts the key back itself, and if it stops first the next deploy does. |
| `restoredStrongerThanRecorded` | On a `foreignKey`'s `created` (or `wouldCreate`) row: a deploy that rebuilt a table set the key aside and stopped before putting it back; the key was disabled or not trusted (on PostgreSQL `NOT VALID` or `NOT ENFORCED`), and this run put it back enabled and trusted (validated and enforced). It is counted as a created key, as any other is. SQL Server and PostgreSQL. |

Any other row has no `reason` key. Schema version 1.4 added it.

**In the Markdown.** After the counts, a successful run's `Summary.md` lists every change by name under **Changes (N)**, so
a pull-request comment shows what a reviewer is approving: ``- column `[dbo].[Orders].[Region]` created``, or under
`WhatIf` ``- column `[dbo].[Orders].[Region]` would be created``. Each name is written as code, so one cannot be read as
Markdown or mention anyone in the comment. Drops come first, then rebuilds, modifications and creations, then
object scripts that ran and data delivered; `unchanged` scripts are left out. Each target gets a heading, and targets
whose changes match share one, so a fleet run names a change once with the targets it reaches. The list stops at 200
lines and says how many more changes `Summary.json` holds, counted as the heading counts them: a line under five targets
is five changes. A failed run lists its changes under "Applied Before The Failure"
instead.

### `instrumented`

| Value | Meaning |
| --- | --- |
| `true` | The run's engine produced a real audit read; the counts and details are populated. |
| `false` | The engine couldn't read the audit (for example, kindling was suppressed), so every count is `0` and `details[]` holds only the databases and schemas `CreateIfMissing` created, or under `WhatIf` would create. A `WhatIf` into a database that does not exist yet reads no audit: its `details[]` names the new database (`wouldCreate`), and every object the package declares would be created in it. |

> **Note:** `instrumented: false` means *unknown*, not *nothing happened*. A run whose audit couldn't be read reports honestly-empty change data rather than pretending zero changes occurred. Read the progress log for what the run actually did in that case.

## unsupportedDowngrade — features the target couldn't take

When a package declares a feature the detected target version can't support — an expression statistic on PostgreSQL below 14, a `CHECK` constraint on MySQL below 8.0.16, a descending or invisible index on an older MariaDB, a data-masked or temporal column on a pre-2016 SQL Server — the default `Target:UnsupportedFeaturePolicy` (`warn`) emits the object *without* the unsupported aspect and records the fact here. The deploy succeeds; the report is your receipt for exactly what was relaxed. (Set the policy to `fail` and the run aborts instead of degrading — see the [SchemaQuench reference](schemaquench.md).)

These downgrades are recorded **separately** from `objectChanges` — they are not a `details[]` action — because a degraded object is a distinct outcome from a created, modified, or dropped one: the object landed, but not at full fidelity.

```jsonc
// the unsupportedDowngrade member of Summary.json
"unsupportedDowngrade": {
  "downgrades": [
    { "feature": "expression statistics (PG14)", "objectName": "public.metric.ST_metric_expr", "server": "pg13", "database": "Metrics" },
    { "feature": "CHECK constraint (MySQL 8.0.16)", "objectName": "Ledger.CK_Ledger_Amount", "server": "mysql57", "database": "Ledger" }
  ]
}
```

| Key | Meaning |
| --- | --- |
| `downgrades[]` | One entry per object emitted in a degraded form, on each target where it was. A run that reaches several targets lists the same object once for every target that lacks the feature. |
| `downgrades[].feature` | The feature that was relaxed, tagged with the version it needs — for example `expression statistics (PG14)`, `INDEX (invisible, MySQL 8.0 / MariaDB 10.6)`. |
| `downgrades[].objectName` | The affected object, `schema.table.item`. |
| `downgrades[].server`, `downgrades[].database` | The target the object was degraded on. |
| `downgrades[].schema` | The schema template's tenant the object was degraded in; omitted for a regular template. |

The whole field is `null` when nothing was degraded. In `Summary.md` the same information renders under an **Unsupported Feature Downgrades** heading, grouped under a heading per target as the Changes list is, targets whose downgrades match sharing one — the human-readable receipt a reviewer reads after a mixed-version release.

## Cross-platform

The report shape is identical on SQL Server, PostgreSQL, MySQL, and MariaDB — same keys, same nesting, same enum values. The `platform` field tells you which engine produced it, and some `details[]` object types are engine-specific (the list under [`details[]`](#details) names the engines for each: sequences on SQL Server, PostgreSQL and MariaDB, for one), but the contract is one shape across all four. A dashboard that parses a SQL Server report parses a MySQL or MariaDB one unchanged.

## What's next

- The `failures[]` block is the structured twin of the failure triage roll-up — for the per-engine error codes and where each engine logs its faults, see [Error Codes & Reporting Channels](error-codes-and-reporting.md).
- For the full set of SchemaQuench switches and settings, see the [SchemaQuench reference](schemaquench.md).
- When a run comes back red and you need the hands-on recovery method, see the [troubleshooting guide](../guide/12-troubleshooting.md).
