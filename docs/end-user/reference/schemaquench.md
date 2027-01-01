# SchemaQuench Reference

Take your declared schema and harden it onto a live database -- that's what SchemaQuench does. It reads a schema package, connects to the target server, and transforms each database to match the desired state. No hand-written ALTER scripts, no guessing what changed. Run it against dev, staging, and production with the same package, the same confidence, and the same boring, predictable result every time. SchemaQuench compares current state against desired state, makes only the changes necessary, and tracks migration scripts so they execute only once.

One executable, four platforms. The product's `Platform` value (`SqlServer`, `PostgreSQL`, `MySQL`, or `MariaDb`) tells SchemaQuench which adapter, which DDL flavor, and which set of helper procedures to use. Everything else looks the same.

---

## Invocation

SchemaQuench ships as part of the SchemaSmith distribution — see the [Installation guide](../guide/installation.md) for how to get the binary on your PATH. Run it from the directory containing `SchemaQuench.settings.json`:

```bash
SchemaQuench
```

Common switches:

```bash
SchemaQuench --ConfigFile:path/to/alternate.settings.json
SchemaQuench --LogPath:path/to/logs

# Pre-flight diagnostics (no deployment)
SchemaQuench --TestConnection     # validate connections + MinimumVersion, then exit
SchemaQuench --PreviewTargets     # validate connections + MinimumVersion + show target report, then exit
SchemaQuench --WhatIf             # dry run: log the SQL a deployment would run, change none of your objects
SchemaQuench --Drift --Tables:dbo.Orders,dbo.OrderLines   # does each target still match, for these tables only

# The JSON Schema of this version's deployment summary (Summary.json); needs no settings file
SchemaQuench --WriteSummarySchema:deployment-summary.schema.json

# SQL Server
SchemaQuench --ConnectionString:"Data Source=myserver;Initial Catalog=master;User ID=sa;Password=secret;TrustServerCertificate=True;"

# PostgreSQL
SchemaQuench --ConnectionString:"Host=myserver;Port=5432;Database=postgres;Username=deploy;Password=secret;"

# MySQL
SchemaQuench --ConnectionString:"Server=myserver;Port=3306;Database=mysql;User=deploy;Password=secret;AllowUserVariables=true;"
```

The `--ConnectionString` switch bypasses all `Target` settings and passes the value directly to the platform-appropriate driver. On MySQL and MariaDB the string must include `AllowUserVariables=true`: SchemaSmith's procedures run prepared statements that use user variables, and the connection SchemaQuench builds from `Target` settings always sets it. An override without it logs a warning.

---

## Configuration Reference

SchemaQuench reads configuration from `SchemaQuench.settings.json` (or the file specified by `--ConfigFile`), environment variables with the `SmithySettings_` prefix, and command-line switches. Later sources override earlier ones. For the shared configuration system see the [Configuration Reference](configuration.md).

### Target Connection Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Target:Server` | string | `localhost` | Database server hostname or IP. When the key is absent, SchemaQuench deploys to `localhost`; when no settings file was read either, the log says so before it connects. |
| `Target:Port` | string | platform default | TCP port. SQL Server `1433`, PostgreSQL `5432`, MySQL `3306`, MariaDB `3306`. |
| `Target:User` | string | _(empty)_ | Login username. SQL Server allows blank for Windows auth. |
| `Target:Password` | string | _(empty)_ | Login password. |
| `Target:IntegratedSecurity` | bool | `false` | **SQL Server only.** Set to `true` to force Windows Authentication, superseding any configured `User`/`Password`. See [Individual connection settings](configuration.md#individual-connection-settings). |
| `Target:SecondaryServers` | string or array | _(empty)_ | **SQL Server only.** Additional servers (Availability Group secondaries) to quench in parallel with the primary: a JSON array, one server per item (`["replica-1,14330", "replica-2"]`), or a comma-separated string, where an all-digit item is the port of the server before it. See [Secondary Servers](#secondary-servers). |
| `Target:ConnectionProperties` | object | `{}` | Arbitrary key-value pairs appended to the connection string. Platform-specific keys -- see the [Configuration Reference](configuration.md#connection-configuration). |

### Target Scope Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Target:Templates` | string array | `[]` | Run only these templates. Empty array means no filter -- all templates run. See [Target](#target). |
| `Target:Databases` | string array | `[]` | Run only against these databases. Empty array means no filter -- all discovered databases run. See [Target](#target). |
| `Target:Schemas` | string array | `[]` | **SQL Server and PostgreSQL**, where schema templates apply. Run only against these schema names. Empty array means no filter -- all discovered schemas run. Applies only to schema-template iterations. See [Target](#target). |
| `Target:Tables` | string array | `[]` | **`--Drift` and `--WhatIf` only.** Check only these tables, named as the package declares them: `Name` or `Schema.Name`, bare or in the engine's quotes. Empty array means every table. A deploy that carries it is refused. Also `--Tables:<list>` on the command line. See [Checking some tables](#checking-some-tables). |
| `Target:TemplateTargets` | object | `{}` | Per-template target override, keyed by template name: supplies that template's databases (and schemas) for this environment in place of its `DatabaseIdentificationScript` / `SchemaIdentificationScript`. See [TemplateTargets](#templatetargets). |

### Behavior Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `SchemaPackagePath` | string | _(required)_ | Path to the schema package directory or ZIP file. |
| `WhatIfONLY` | bool | `false` | Dry-run mode. Generates SQL without executing. The `--WhatIf` switch turns it on for one run. |
| `KindleTheForge` | bool | `true` | Deploy SchemaSmith helper procedures and the migration tracking table to each target database before quenching. |
| `ForceReKindle` | bool | `false` | Re-deploy SchemaSmith's helper procedures even when the in-database kindle stamp is current. The `--ForceReKindle` switch turns it on for one run. See [ForceReKindle](#forcerekindle). |
| `UpdateTables` | bool | `true` | Apply table structure changes (columns, indexes, constraints, foreign keys) from the schema package. |
| `OnlineApply` | string | `Off` | `Off`, `Prefer` or `Require`: whether a deploy uses the engine's lower-lock forms of index and column changes. A table's own `OnlineApply` overrides it. Any other value stops the run with exit code `2` before a server is contacted. See [OnlineApply](configuration.md#onlineapply). |
| `OnlineApplyMaxDuration` | int | _(unset)_ | **SQL Server only.** Whole minutes, 1 to 10080. From SQL Server 2019, makes each new index a resumable build. Unset, nothing is resumable. A value outside that range, or not a whole number, stops the run with exit code `2` before a server is contacted, on every engine. See [OnlineApplyMaxDuration](configuration.md#onlineapplymaxduration). |
| `RebuildPolicyMode` | string | _(unset)_ | The environment tier of the rebuild policy: `NEVER`, `ALWAYS` or `THRESHOLD`, deciding when SchemaQuench rebuilds a table instead of altering it in place. A product, template or table that declares its own policy replaces it whole. With no policy declared anywhere, tables are altered in place. See [RebuildPolicy](configuration.md#rebuildpolicy). |
| `RebuildPolicyThreshold` | int | _(unset)_ | With `THRESHOLD`, the number of pending column modifications that triggers a rebuild. |
| `RebuildPolicyOnOrderMismatch` | bool | _(unset)_ | `true` also rebuilds a table whose deployed column order has drifted from the package. Composes with any mode. On MySQL and MariaDB under `OnlineApply` `Prefer` or `Require`, a table rebuilt only for its column order has its columns moved into order in place instead. See [OnlineApply](configuration.md#onlineapply). |
| `SystemVersioningAlterHistory` | string | _(unset)_ | **MariaDB only.** `KEEP` lets a column change on a system-versioned table proceed, and rewrites the stored history to match. Unset, MariaDB refuses the change. See [SystemVersioningAlterHistory](configuration.md#systemversioningalterhistory). |
| `DeliverData` | bool | `true` | Run the per-table `DataDelivery` step and the `TableData`-slot scripts. Set to `false` to ship a structure-only deployment that leaves reference data untouched -- pairs naturally with `UpdateTables: true` for "deploy schema, skip data" pipelines. |
| `RunScriptsTwice` | bool | `false` | Run object scripts twice to verify idempotency. A CI/testing tool. |
| `Target:SkipUnchangedObjects` | bool | `true` | Do not re-run an object script whose text is unchanged since it last applied and whose object the server still renders as it was left. A hand change on the server, an edited script, an `[ALWAYS]` name or a `-- SchemaSmith: AlwaysRun` comment runs it again. The key lives under `Target`; a top-level `SkipUnchangedObjects` is not read. See [Unchanged Object Scripts](#unchanged-object-scripts). |
| `Target:UnsupportedFeaturePolicy` | string | `warn` | What to do when the package declares a feature the detected target version cannot support. `warn` emits the object without the unsupported aspect and records it in the deployment summary; `fail` aborts the run with a message naming the feature and the version it requires. Any other value stops the run with exit code `2` before any server is contacted. See [Version-adaptive code generation](engine-compatibility.md#version-adaptive-code-generation). |
| `Target:CompatEncoding` | string | `auto` | **SQL Server only.** `auto`, `legacy` (XML) or `modern` (JSON): how SchemaSmith hands its own parsed schema model to SQL Server. `auto` picks from the detected compatibility level and server version; the override is a diagnostic escape hatch, not a tuning knob. See [Forcing the encoding](engine-compatibility.md#forcing-the-encoding). |
| `Target:DestructiveChangePolicy` | string | `warn` | What a deploy does about dropping a table or column the package no longer declares, or a PostgreSQL policy it does not declare: `allow`, `warn` (log and summary), or `fail` (refuse the step before anything in it is dropped). An unknown value stops the run. See [DestructiveChangePolicy](configuration.md#destructivechangepolicy). |
| `Target:AcceptDestructive` | string | `""` | The destructive changes that are intended, as `schema.table` or `schema.table.column`, separated by `;`; they go ahead under `fail`. Set per run, not in the package. |
| `Target:LockTimeoutSeconds` | int | _(engine default)_ | How long one statement waits for a lock another session holds (1--86400). Set on every connection the deploy opens. Unset, a deploy waits as the engine does: on SQL Server and PostgreSQL, forever; on MySQL and MariaDB, the server's `lock_wait_timeout` (a year on MySQL and a day on MariaDB by default), with nothing printed while it waits. See [Timeouts and contention](configuration.md#timeouts-and-contention). |
| `Target:ContentionRetryAttempts` | int | `20` | How many times a statement that timed out waiting for a lock, lost a deadlock, or (MySQL and MariaDB) found a table being changed by another session's DDL (error 1684) is run (1--100). SchemaSmith's own steps and the kindle only; scripts and data delivery are never retried. |
| `Target:CommandTimeoutSeconds` | int | `0` | How long any one command the deploy sends may run, SchemaSmith's own steps included; `0` is no limit, and at most `2000000` (about 23 days). Leave room for the slowest of them on a busy server: SchemaSmith's own table step has taken 15-29 seconds on MySQL and MariaDB under load. A command stopped by it is not retried. How a script is stopped on MySQL and MariaDB, and when it cannot be: [Timeouts and contention](configuration.md#timeouts-and-contention). |

| `Target:DriftHelperDatabase` | string | _(unset)_ | **MySQL and MariaDB.** The database a `--Drift` check kindles SchemaSmith's helpers into, so the target is left untouched. It must exist and the drift account must own it. Read only by `--Drift`. See [How it reads the targets](#how-it-reads-the-targets). |
| `TrackRunOnceMigrations` | bool | `true` | Track run-once migration scripts. When `false`, all scripts run on every deployment. |
| `PruneObsoleteMigrationTracking` | bool | `true` | Remove tracking entries for scripts no longer in the package. When `Target` filters are active, prune is restricted to the targeted scope. See [PruneObsoleteMigrationTracking](#pruneobsoletemigrationtracking). |
| `CheckpointDirectory` | string | `""` | Directory for checkpoint files used by `--ResumeQuench`. When blank, defaults to a per-platform temp location. See [Checkpoint and Resume](#checkpoint-and-resume). |
| `MaxThreads` | int | `10` | Maximum parallel work units. Covers both database-level and schema-level iterations. Range 1--20; a value outside it, or one that is not a whole number, falls back to `10`. See [MaxThreads](#maxthreads). |
| `ScriptTokens` | object | `{}` | Config-level overrides for product script tokens. |

### Drop Control Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `PreventDrop` | bool | `false` | Environment-wide no-drop protection: when `true`, the drop-by-absence passes listed under [PreventDrop](configuration.md#preventdrop) are suppressed for the run, and it completes normally, itemizing the withheld table, column, foreign-key, constraint, statistic, index and (MariaDB) application-time period drops in the deployment summary's `preventDrop` manifest. Transient drop-then-recreate for a declared change is unaffected. A value other than `true` or `false` stops the run with exit code `2` before any server is contacted. See [PreventDrop](configuration.md#preventdrop). |
| `DropTablesRemovedFromProduct` | bool | `true` | Drop tables that exist in the database but aren't defined in the schema package. Also settable as a `Product.json` property — see [DropTablesRemovedFromProduct](configuration.md#droptablesremovedfromproduct). |
| `DropColumnsRemovedFromProduct` | bool | `true` | Drop columns that exist in the database but aren't defined in the schema package. Resolves across a four-tier cascade (env → product → template → table) with explicit-false-sticky semantics. See [DropColumnsRemovedFromProduct](configuration.md#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | `true` | Drop foreign keys that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropForeignKeysRemovedFromProduct](configuration.md#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | `true` | Drop CHECK constraints that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropCheckConstraintsRemovedFromProduct](configuration.md#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | `true` | **PostgreSQL only.** Drop EXCLUDE constraints that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropExcludeConstraintsRemovedFromProduct](configuration.md#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | `true` | **SQL Server and PostgreSQL.** Drop user-created statistics objects that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropStatisticsRemovedFromProduct](configuration.md#dropstatisticsremovedfromproduct). |
| `DropIndexesRemovedFromProduct` | bool | `true` | Drop a product-owned index (one SchemaSmith created and tracks) that no longer appears in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropIndexesRemovedFromProduct](configuration.md#dropindexesremovedfromproduct). |
| `DropViewsRemovedFromProduct` | bool | `true` | **SQL Server and PostgreSQL.** Drop an indexed or materialized view its template deployed and no longer declares. Three-tier cascade (env → product → template), explicit-false-sticky; an index removed from a declared view follows `DropIndexesRemovedFromProduct`. See [DropViewsRemovedFromProduct](configuration.md#dropviewsremovedfromproduct). |
| `DropUnknownIndexes` | bool | `false` | Drop indexes on managed tables that aren't defined in the schema package -- out-of-band indexes SchemaSmith never created. Three-tier cascade (env → product → template), explicit-false-sticky. See [DropUnknownIndexes](configuration.md#dropunknownindexes). |
| `DropSchemaBoundDependents` | bool | `false` | **SQL Server only.** Drop a `SCHEMABINDING` view or function that is blocking a column change, so the change can be applied and the module recreated afterwards. Three-tier cascade (env → product → template), explicit-false-sticky. See [DropSchemaBoundDependents](configuration.md#dropschemabounddependents). |
| `DropPeriodsRemovedFromProduct` | bool | _(unset)_ | **MariaDB only.** `true` drops an application-time period that the package no longer declares. Unset, the period stays: this flag defaults off, unlike most of the family. A table's own `DropPeriodsRemovedFromProduct` overrides it. See [DropPeriodsRemovedFromProduct](configuration.md#dropperiodsremovedfromproduct). |
| `DropEventsRemovedFromProduct` | bool | `false` | **MySQL and MariaDB.** Drop a scheduled event that exists on the server but no longer appears in the package. Environment-level only: an event has no product, template or table tier. See [DropEventsRemovedFromProduct](configuration.md#dropeventsremovedfromproduct). |

### Logging and Diagnostics Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `VerboseLogging` | bool | `false` | Include informational output from user scripts in the progress log: `PRINT` and low-severity messages on SQL Server, `RAISE NOTICE` and `RAISE WARNING` on PostgreSQL. SchemaSmith's own progress messages always appear. SchemaQuench does not log informational messages from MySQL or MariaDB scripts, so the setting has no effect there. The `--verbose` switch turns it on for one run. |
| `WriteDebugSql` | bool | `false` | Write the SQL of each step SchemaQuench runs to `.sql` files in `ArtifactPath`. The files hold real values, for local debugging only. The `--WriteDebugSql` switch turns it on for one run. See [Debug SQL output](#debug-sql-output). |
| `ArtifactPath` | string | _(unset)_ | Directory where `WriteDebugSql` writes the files. Unset, the current working directory; a relative path is resolved from it. The directory is created if it does not exist. See [ArtifactPath](configuration.md#artifactpath). |
| `FailureContextLines` | int | `25` | How many lines of lead-up context each failure captures in `SchemaQuench - Failures.log`. `0` disables context capture; the roll-up still lists the failed scopes and their errors. See [Failure triage roll-up](configuration.md#failure-triage-roll-up). |
| `BottleneckThresholdMs` | int | `30000` | The milliseconds an individual slot measurement must exceed to be listed as a bottleneck in the deployment summary. See [Tuning bottleneck detection](deployment-summary-report.md#tuning-bottleneck-detection). |
| `ExitNonZeroOnWarning` | bool | `false` | Exit `1` instead of `0` when the run finished but logged a warning, for pipelines that treat warnings as failures. Never lowers or replaces a failure code. The `--ExitNonZeroOnWarning` switch turns it on for one run, and `--ExitNonZeroOnWarning:false` off, whatever the settings file says. See [Exit Codes](#exit-codes). |

| `ExitZeroOnDowngrade` | bool | `false` | Exit `0` instead of `1` when the run finished but downgraded a feature the target lacks. The deployment summary still says `Incomplete` and lists each one. Not applied to a `--Drift` check. The `--ExitZeroOnDowngrade` switch (`:false` to turn it off, whatever the settings file says) turns it on for one run. See [Exit Codes](#exit-codes). |
| `LogHygiene` | object | _(unset)_ | Tunes how sensitive values are kept out of the logs, with the `LogTokens`, `ScrubTokens`, `ScrubPatterns` and `AllowTokens` keys. Unset, the default scrubbing applies. See [Tuning the scrubbing](configuration.md#tuning-the-scrubbing). |

| `LogFormat` | string | `text` | `text` or `json`. `json` writes one JSON object per line to the console and to the log files. Any other value logs a warning and the run logs as text. See [Structured logs](configuration.md#structured-logs). |
| `DeploymentHistory` | string | `on` | `off` (or `false`) writes no row to the target's deployment record. `on` and `true` write it; any other value logs a warning and the row is written. See [Deployment Record](#deployment-record). |
| `DeploymentHistoryRetentionDays` | int | `400` | How many days the deployment record keeps this product's rows; `0` keeps everything. A value that is not a whole number, 0 or more, logs a warning and `400` is used. See [Deployment Record](#deployment-record). |
| `RunLabel`, `RunCommit`, `RunBranch`, `RunRepository`, `RunPipeline`, `RunPipelineRunId`, `RunUrl`, `RunActor`, `RunEnvironment` | string | _(unset)_ | The run identity written into the deployment summary and the deployment record. Each one overrides what was detected from the CI environment; a blank value is unset. See [Run identity settings](configuration.md#run-identity-settings). |

`ScrubArtifacts` is deprecated and does nothing; a settings file that still carries it gets a warning. See [ScrubArtifacts](configuration.md#scrubartifacts).

### Full settings file example

Every setting SchemaQuench reads. Apart from `Server`, `ConnectionProperties` and `SchemaPackagePath`, each is shown at its default, and a setting shown as `""` is not set, so SchemaQuench applies its default behavior.

```json
{
  "Target": {
    "Server": "localhost",
    "Port": "",
    "User": "",
    "Password": "",
    "IntegratedSecurity": false,
    "SecondaryServers": "",
    "ConnectionProperties": {
      "TrustServerCertificate": "True"
    },
    "Templates": [],
    "Databases": [],
    "Schemas": [],
    "Tables": [],
    "TemplateTargets": {},
    "SkipUnchangedObjects": true,
    "UnsupportedFeaturePolicy": "warn",
    "CompatEncoding": "",
    "DestructiveChangePolicy": "warn",
    "AcceptDestructive": "",
    "LockTimeoutSeconds": "",
    "ContentionRetryAttempts": 20,
    "CommandTimeoutSeconds": 0,
    "DriftHelperDatabase": ""
  },
  "SchemaPackagePath": "./MyProduct",
  "WhatIfONLY": false,
  "KindleTheForge": true,
  "ForceReKindle": false,
  "UpdateTables": true,
  "OnlineApply": "Off",
  "OnlineApplyMaxDuration": "",
  "RebuildPolicyMode": "",
  "RebuildPolicyThreshold": "",
  "RebuildPolicyOnOrderMismatch": "",
  "SystemVersioningAlterHistory": "",
  "DeliverData": true,
  "RunScriptsTwice": false,
  "TrackRunOnceMigrations": true,
  "PruneObsoleteMigrationTracking": true,
  "CheckpointDirectory": "",
  "MaxThreads": 10,
  "ScriptTokens": {},
  "PreventDrop": false,
  "DropTablesRemovedFromProduct": true,
  "DropColumnsRemovedFromProduct": true,
  "DropForeignKeysRemovedFromProduct": true,
  "DropCheckConstraintsRemovedFromProduct": true,
  "DropExcludeConstraintsRemovedFromProduct": true,
  "DropStatisticsRemovedFromProduct": true,
  "DropIndexesRemovedFromProduct": true,
  "DropViewsRemovedFromProduct": true,
  "DropUnknownIndexes": "",
  "DropSchemaBoundDependents": "",
  "DropPeriodsRemovedFromProduct": "",
  "DropEventsRemovedFromProduct": false,
  "VerboseLogging": false,
  "WriteDebugSql": false,
  "ArtifactPath": "",
  "FailureContextLines": 25,
  "BottleneckThresholdMs": 30000,
  "ExitNonZeroOnWarning": false,
  "ExitZeroOnDowngrade": false,
  "LogFormat": "text",
  "DeploymentHistory": "on",
  "DeploymentHistoryRetentionDays": 400,
  "RunLabel": "",
  "RunCommit": "",
  "RunBranch": "",
  "RunRepository": "",
  "RunPipeline": "",
  "RunPipelineRunId": "",
  "RunUrl": "",
  "RunActor": "",
  "RunEnvironment": "",
  "LogHygiene": {
    "LogTokens": true
  }
}
```

`DropUnknownIndexes` and `DropSchemaBoundDependents` default to `false` but are shown as `""` on purpose. An explicit `false` at the environment tier is sticky: it locks the flag off for every product and template, so a product that turns it on is overruled. Leaving it unset lets them decide.

Settings that apply to one engine or a subset: `Target:IntegratedSecurity`, `Target:SecondaryServers`, `Target:CompatEncoding`, `OnlineApplyMaxDuration` and `DropSchemaBoundDependents` are SQL Server only; `Target:Schemas`, `DropStatisticsRemovedFromProduct` and `DropViewsRemovedFromProduct` apply on SQL Server and PostgreSQL; `DropExcludeConstraintsRemovedFromProduct` is PostgreSQL only; `DropEventsRemovedFromProduct` and `Target:DriftHelperDatabase` apply on MySQL and MariaDB; `DropPeriodsRemovedFromProduct` and `SystemVersioningAlterHistory` are MariaDB only. `VerboseLogging` has no effect on MySQL or MariaDB.

For environment variable mapping, see [Configuration Reference -- Environment Variables](configuration.md#environment-variables).

---

## Secondary Servers

SQL Server deployments targeting Availability Groups can quench to a primary plus one or more secondary servers in parallel. Configure secondaries on `Target`:

```json
{
  "Target": {
    "Server": "primary-replica",
    "SecondaryServers": "secondary-1,secondary-2"
  }
}
```

A secondary on another port is named `host,port`, as for `Target:Server`. Use an array to list such servers, one per item: `"SecondaryServers": ["replica-1,14330", "replica-2,14330"]`. In the comma-separated string an all-digit item is read as the port of the server before it, so `"replica-1,14330,replica-2"` names two servers.

When a secondary list is configured, SchemaQuench routes each product-level folder to the right server based on its `ServerToQuench` setting (`Primary`, `Secondary`, or `Both`). A template is routed the same way by its own `ServerToQuench` in `Template.json`: it runs the whole [database quench sequence](#database-quench-sequence) -- kindling, tables, scripts and data -- on every server the setting names, and `Primary` is the default, so a template that says nothing runs on the primary only. Without a secondary list, a `Secondary` folder is skipped (and logged), never run on the primary. See [Schema Packages -- Secondary Servers](schema-packages.md#secondary-servers) for the package side of the configuration.

> **PostgreSQL, MySQL, and MariaDB** deployments use a single connection. Replication and read-only standbys are typically managed at the database engine level, not by the deployment tool.

---

## Target

Selective execution scope narrows a deployment to a subset of the work the product would otherwise perform. The most common use is deploying to a single newly-onboarded tenant without re-running the full product, canary-deploying a hotfix to one tenant to verify it before rolling out, or re-running a single template after a configuration change. Without `Target`, every template runs against every discovered database and schema.

### Filter dimensions

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Target:Templates` | string array | `[]` | Run only these templates. Empty array means no filter -- all templates run. |
| `Target:Databases` | string array | `[]` | Run only against these databases, matched in any case where the server's names ignore it. Empty array means no filter -- all discovered databases run. |
| `Target:Schemas` | string array | `[]` | Run only against these schema names. Empty array means no filter -- all discovered schemas run. On SQL Server a name with no exact match is matched in any case. Applies only to schema-template iterations; regular-template work units bypass this filter entirely. |

The three dimensions filter AND together. Setting `Target:Templates: ["TenantWorkspace"]` and `Target:Schemas: ["tenant_newco"]` runs only the TenantWorkspace template, and within that template only the iteration where the schema is `tenant_newco`. Unmatched work units are skipped before any database connections open for them.

SchemaQuench validates filter values against the discovered universe before dispatching any work. A value that doesn't match anything in the discovered set fails immediately with a diagnostic that lists the available options, so a typo surfaces as a clear error rather than a silent empty run.

> **Warning:** When `Target` filters are active, `PruneObsoleteMigrationTracking` is restricted to the targeted scope. This is intentional -- pruning tracking rows outside the targeted scope would delete correct records of migrations applied against databases and schemas that you explicitly excluded from this run. See [PruneObsoleteMigrationTracking](#pruneobsoletemigrationtracking) for the full rule.

### Onboarding example

Deploy TenantWorkspace to a newly-onboarded tenant without touching any existing tenants:

```json
{
  "Target": {
    "Server": "production-db",
    "Templates": ["TenantWorkspace"],
    "Schemas": ["tenant_newco"]
  }
}
```

With this configuration, SchemaQuench runs `TenantWorkspace` and skips every other template in `TemplateOrder`. Within `TenantWorkspace`, it runs only the `tenant_newco` iteration -- `tenant_acme`, `tenant_beta`, and all other tenants are untouched, and their tracking rows in `CompletedMigrationScripts` are preserved exactly.

For a full narrative walkthrough of tenant onboarding, see [Onboarding a new tenant](../guide/10-multi-tenant-deployments.md#onboarding-a-new-tenant).

---

## TemplateTargets

`Target.TemplateTargets` lets the deployment system OWN the universe a schema template fans out across, instead of asking the target server to enumerate it. A template's `DatabaseIdentificationScript` / `SchemaIdentificationScript` still defines the package's contract -- this block replaces the script's result at runtime for one named template, per environment. The pattern unlocks single-canonical-package deployments where each environment's settings file declares which tenants belong on that target, and SchemaQuench reconciles existence (optionally provisioning what's missing) before deploying.

```json
{
  "Target": {
    "TemplateTargets": {
      "TenantBody": {
        "Databases": ["tenant_acme", "tenant_globex"],
        "Schemas":   ["acme", "globex"],
        "CreateIfMissing": true
      },
      "Shared": {
        "Databases": ["tenant_acme"]
      }
    }
  }
}
```

Each key under `TemplateTargets` is a template name as declared in `Product.json.TemplateOrder`. The value is an object with three optional properties.

### Databases

String array. Replaces the result of the named template's `DatabaseIdentificationScript` for this run. When set, the listed databases ARE the universe -- the discovery script does not run. The template must declare a `DatabaseIdentificationScript` in its `Template.json`; if you don't need real discovery, the recommended marker is `"SELECT 'CONFIG-DRIVEN' AS DatabaseName WHERE 1=0"` -- a placeholder that returns no rows and signals "this template is database-fan-out, the universe lives in settings."

### Schemas

String array. Replaces the result of the named template's `SchemaIdentificationScript` for this run. Same shape, same recommended placeholder: `"SELECT 'CONFIG-DRIVEN' AS SchemaName WHERE 1=0"`. When both axes are overridden on a schema template, the cross-product becomes the work-unit set: two databases × two schemas = four iterations.

> **MySQL and MariaDB:** The schema axis does not apply -- MySQL and MariaDB have no schema-inside-database concept. `TemplateTargets.<template>.Schemas` is rejected on MySQL and MariaDB templates: it requires a `SchemaIdentificationScript`, and on these engines that key is only a deprecated alias, migrated to `DatabaseIdentificationScript` at load. Use the database axis instead; multi-tenant on MySQL and MariaDB is database-per-tenant.

### CreateIfMissing

Boolean. Default `false`. Controls what happens when an entry in `Databases` or `Schemas` doesn't exist on the target server:

| State | `CreateIfMissing: true` | `CreateIfMissing: false` (default) |
|---|---|---|
| Target exists | Deploy normally | Deploy normally |
| Target missing | Provision (DDL), then deploy | Skip with info log, no error |

When `true`, SchemaQuench issues idempotent per-engine DDL (`CREATE SCHEMA IF NOT EXISTS` on PostgreSQL, the `sys.schemas`-guarded `EXEC('CREATE SCHEMA …')` pattern on SQL Server, `CREATE DATABASE IF NOT EXISTS` on MySQL and MariaDB) before deploying into the new target. Database provisioning runs against the engine's admin database (`master` / `postgres` / `information_schema`) by re-targeting the connection -- the credential the user supplied to SchemaQuench must carry `CREATE DATABASE` privilege there. When `false` and a target is missing, the engine emits an info log naming the skipped target and continues with the rest of the override list; no work units run for the missing target, no error.

Under WhatIf nothing is created: a missing database is reported as one it would create, and its units as deploying every object the template declares into the new, empty database. Nothing connects to it, and the run succeeds as the real one would. A schema template that discovers its schemas there reports that they are discovered once the database exists.

> **Warning:** Provisioning requires elevated privileges. `CreateIfMissing: true` on the database axis needs `CREATE DATABASE` on the engine's admin database; on the schema axis it needs `CREATE SCHEMA` on the target database. A permission denial surfaces an actionable diagnostic naming the missing privilege, but the deployment fails fast at that target. If your deployment account is intentionally low-privilege, leave `CreateIfMissing: false` and provision externally; SchemaQuench will pick the targets up as soon as they exist.

### Validation

`TemplateTargets` is validated against the loaded product before any deployment work runs. Six rules fail fast with a precise diagnostic naming the offending entry: unknown template name, template excluded by `Target.Templates`, empty entry (no `Databases` and no `Schemas`), `Schemas` declared without a `SchemaIdentificationScript` on the template, `Databases` declared without a `DatabaseIdentificationScript`, and filter values composing with `Target.Databases` / `Target.Schemas` to produce an empty universe. A misconfiguration cannot reach a deployment connection.

### Filter composition

`TemplateTargets` replaces the SOURCE of a template's fan-out universe; `Target.Templates` / `Target.Databases` / `Target.Schemas` still filter the result. The override produces the universe, then the filters narrow it. See [Target](#target) for the filter semantics -- composition is straightforward: `Target.Databases` keeps only entries that match its allow-list (whether those entries came from discovery or an override), and the same applies for `Target.Schemas`.

> **Tip:** For users who don't need declarative provisioning and are happy letting discovery scripts return the live universe, the existing `DatabaseIdentificationScript` / `SchemaIdentificationScript` (which can interpolate query-tokens, read tenant tables, or query system catalogs) remains the right tool. Reach for `TemplateTargets` when the deployment system needs to OWN the universe declaratively -- typically when one canonical package ships to multiple environments with per-environment tenant rosters.

For a worked end-to-end example -- single canonical package, per-region settings files, first-run provisioning, subsequent-run idempotent refresh, onboarding a new tenant -- see [Region-rotated tenant rosters](../guide/10-multi-tenant-deployments.md#region-rotated-tenant-rosters).

---

## MaxThreads

The `MaxThreads` setting controls how many of a template's work units run concurrently. A work unit is one database iteration for a regular template, or one `(database, schema)` iteration for a schema template. Templates themselves run one at a time, in `TemplateOrder`, so the limit applies within each template and two templates never run at once.

Default: `10`. Range: `1`--`20`. A value outside that range, or one that does not parse as a whole number, is replaced by the default, with a warning in the progress log naming the value (`MaxThreads '32' is not a whole number from 1 to 20; using 10.`), so `MaxThreads: 32` runs ten at a time, not twenty.

With schema templates, a single database can contribute many work units -- one per discovered schema. A product with a single `TenantWorkspace` template applied to one database hosting 100 tenant schemas produces 100 work units. At `MaxThreads: 8`, the dispatcher runs up to 8 of that template's schema iterations concurrently, across however many databases are in scope.

> **Note:** A template with `AllowParallel: false` runs its iterations one at a time. Templates never run concurrently, so the setting governs only that template's own iterations. See [AllowParallel](schema-packages.md#allowparallel) for the per-template parallel-disable case.

> **PostgreSQL `max_connections` sizing:** Each active work unit holds roughly four PG connections at peak (one main quench connection plus per-iteration sub-operations). At default `MaxThreads: 10`, plan for around 45 concurrent connections from SchemaQuench. At the cap `MaxThreads: 20`, plan for around 85. Size `max_connections` on the target as `MaxThreads × 4 + headroom for other apps, admin, and monitoring`. PostgreSQL's default `max_connections=100` covers default `MaxThreads` comfortably; tune the database ceiling proportionally if you raise `MaxThreads` or share the server with heavy workloads.

---

## ContinueOnDatabaseFailure

`ContinueOnDatabaseFailure` governs regular templates. When it is `true` (the default), one database's failure does not abort the product run; SchemaQuench logs the failure, continues processing remaining databases, and exits with code 2 after all work units have completed or failed. Continuing does not make the run complete: after any failure, the product's `After Product` scripts and its `VersionStampScript` are skipped, so the next run is not told this version is deployed. A later `--ResumeQuench` that finishes the failed work runs them.

When `false`, the first database-level failure aborts subsequent iterations. In-flight work units drain naturally -- SchemaQuench does not cancel active database connections because an incomplete transaction is more hazardous than a completed one. The product run exits with code 2.

`ContinueOnDatabaseFailure` is set in `Template.json`, not in `SchemaQuench.settings.json` -- it is a per-template property, not a global switch. The default is `true`:

```json
{
  "Name": "CustomerDB",
  "DatabaseIdentificationScript": "...",
  "ContinueOnDatabaseFailure": false
}
```

A schema template ignores `ContinueOnDatabaseFailure`: every failure inside it -- a bad `DatabaseIdentificationScript`, an unreachable server, a failed schema iteration -- is governed by `ContinueOnSchemaFailure`. See [ContinueOnSchemaFailure](#continueonschemafailure).

---

## ContinueOnSchemaFailure

Schema templates fan out across multiple schema iterations inside a database. `ContinueOnSchemaFailure` controls what happens when one of those iterations fails. This is a template-level property defined in `Template.json` -- see [Failure isolation](schema-packages.md#failure-isolation) in the Schema Packages reference for the property definition and JSON examples.

When `true` (the default), a single schema iteration's failure does not halt the others. The failed iteration logs an error, the remaining iterations continue, and the product run exits with code 2 after all iterations have completed or failed. This is the appropriate default for production multi-tenant deployments where one tenant's problem should not block every other tenant.

When `false`, the first iteration failure stops the dispatcher: no new iterations start, in-flight iterations drain naturally, and subsequent templates in `TemplateOrder` do not run.

**How failures surface.** Each iteration's log lines carry a `[Schema: <name>]` prefix, so failures are traceable per tenant even in a parallel run. The deployment log will show the per-iteration error line for the failed schema, then continue with remaining iterations (in continue mode) or stop (in abort mode). The exit code is 2 whenever any iteration failed, regardless of mode.

`ContinueOnSchemaFailure` is ignored on regular templates. If set non-default on a regular template, SchemaQuench logs a warning at load time. For failure isolation on a regular template, use `ContinueOnDatabaseFailure`; a schema template ignores it.

---

## Deployment Execution Flow

When SchemaQuench runs, the product quench executes these steps in order:

1. **Log product info** -- Logs the product name, platform, template order, validation script, and any configured script tokens.
2. **Check online settings** -- Reads `OnlineApply` and `OnlineApplyMaxDuration`. A value neither accepts stops the run before any server is contacted.
3. **Test server connection** -- Opens a connection to the target server and runs a platform-appropriate liveness check. Aborts if the connection fails.
4. **Check server versions** -- Reads each server's version and checks it against the oldest version SchemaSmith supports, then against `Product.MinimumVersion` when the product declares one. Aborts if a server is below either. See [Engine Version Compatibility](engine-compatibility.md).
5. **Validate server** -- If `Product.ValidationScript` is configured, executes it against the platform's administrative database (`master` on SQL Server, `postgres` on PostgreSQL, `information_schema` on MySQL and MariaDB). Aborts if the result is falsy.
6. **Validate baseline** -- If `Product.BaselineValidationScript` is configured, executes it. Aborts if the result is falsy.
7. **Resolve product tokens** -- If the product declares query tokens, runs each query on the administrative connection and substitutes the results into the product-level scripts.
8. **Load and check templates** -- Loads every template in `Product.TemplateOrder`, merging template-level `ScriptTokens` over the product token set, then checks `TemplateTargets` and `Target.Templates` against them and, on a MySQL or MariaDB server that folds table names, refuses two tables differing only in case. None of this touches a database, so an error here stops the run before anything has changed.
9. **Server settings** -- If the package has a `ServerSettings.json`, applies the settings it declares on the primary server and, on SQL Server, on each secondary server. Without the file no server is contacted for this step. Never checkpointed, so a resumed run applies them again. See [Server and Database Settings](../guide/13-server-settings.md).
10. **Product Before scripts** -- Executes scripts from `Before Product` folder(s). On SQL Server with secondary servers, scripts run in parallel to all eligible servers.
11. **Quench each template** -- For each template in scope, in `Product.TemplateOrder`:
   - Executes `DatabaseIdentificationScript` against the administrative database to discover target databases.
   - For schema templates: executes `SchemaIdentificationScript` against each discovered database to produce one work unit per `(database, schema)` pair. For regular templates: one work unit per discovered database.
   - Dispatches all work units to a pool of up to `MaxThreads` concurrent workers. Each worker runs the full [database quench sequence](#database-quench-sequence) for its assigned iteration.
   - If any iteration fails, logs the failure. Failure routing follows the template's `ContinueOnDatabaseFailure` (regular templates) or `ContinueOnSchemaFailure` (schema templates) settings.
12. **Product After scripts** -- Executes scripts from `After Product` folder(s). Skipped when any template failed.
13. **Stamp product version** -- If `Product.VersionStampScript` is configured, executes it. Skipped when any template failed.
14. **Log completion** -- Logs "Completed quench of {ProductName}".
2. **Test server connection** -- Opens a connection to the target server and runs a platform-appropriate liveness check. Aborts if the connection fails.
3. **Validate server** -- If `Product.ValidationScript` is configured, executes it against the platform's administrative database (`master` on SQL Server, `postgres` on PostgreSQL, `information_schema` on MySQL and MariaDB). Aborts if the result is falsy.
4. **Validate baseline** -- If `Product.BaselineValidationScript` is configured, executes it. Aborts if the result is falsy.
5. **Load and check templates** -- Loads every template in `Product.TemplateOrder`, merging template-level `ScriptTokens` over the product token set, then checks `TemplateTargets` and `Target.Templates` against them and, on a MySQL or MariaDB server that folds table names, refuses two tables differing only in case. None of this touches a database, so an error here stops the run before anything has changed.
6. **Product Before scripts** -- Executes scripts from `Before Product` folder(s). On SQL Server with secondary servers, scripts run in parallel to all eligible servers.
7. **Quench each template** -- For each template in scope, in `Product.TemplateOrder`:
   - Executes `DatabaseIdentificationScript` against the administrative database to discover target databases.
   - For schema templates: executes `SchemaIdentificationScript` against each discovered database to produce one work unit per `(database, schema)` pair. For regular templates: one work unit per discovered database.
   - Dispatches all work units to a pool of up to `MaxThreads` concurrent workers. Each worker runs the full [database quench sequence](#database-quench-sequence) for its assigned iteration.
   - If any iteration fails, logs the failure. Failure routing follows the template's `ContinueOnDatabaseFailure` (regular templates) or `ContinueOnSchemaFailure` (schema templates) settings.
8. **Product After scripts** -- Executes scripts from `After Product` folder(s).
9. **Stamp product version** -- If `Product.VersionStampScript` is configured, executes it.
10. **Log completion** -- Logs "Completed quench of {ProductName}".

After the quench returns, the calling program backs up log files to a numbered directory and exits with code 0 (see [Exit Codes](configuration.md#exit-codes)).

---

## Database Quench Sequence

For each work unit dispatched by a template -- one identified database for regular templates, one `(database, schema)` pair for schema templates -- the database quench runs the following sequence. All steps execute on the identified database. For schema templates, the active schema name is available throughout as `{{SchemaName}}`.

This list is the authoritative order. A step named for a procedure (`ModifiedTableQuench`, `ForeignKeyQuench`) is the procedure SchemaQuench calls on the target; the engine-specific work inside each is listed under [Modular Quench Procedures](#modular-quench-procedures). Steps marked *checkpointed* are the ones a [resumed run](#checkpoint-and-resume) can skip.

1. **Target checks** -- A template with `SkipIfReadOnly` skips a read-only target (Availability Group secondary, hot standby, replica) and counts it as a success. For a schema template, the iteration's schema is checked; a missing one is provisioned or skipped per [CreateIfMissing](#createifmissing).
2. **Detect the version** -- The server version and, on SQL Server, the database compatibility level are read once, up front; SQL Server also enforces its compatibility floor and selects the model-ingest encoding here. The values become the `{{ServerMajorVersion}}` and `{{CompatibilityLevel}}` tokens.
3. **Folder gates** -- Every template folder with a `ShouldApplyExpression` is evaluated against this database (and schema), and the scripts of a folder whose gate is false leave every slot list for this iteration. The version tokens are then substituted into the scripts and the table, view, event, type and sequence payloads. See [When each gate is evaluated](#when-each-gate-is-evaluated).
4. **Kindle the Forge** -- Installs or refreshes SchemaSmith's helper procedures, functions and tables, stamp-gated so an up-to-date database pays one read. Never checkpointed; skipped when `KindleTheForge` is `false`. See [What SchemaSmith Installs In Your Database](#what-schemasmith-installs-in-your-database).
5. **Validate baseline** -- Executes `Template.BaselineValidationScript` if configured; a falsy result or an error stops the deploy. Checkpointed as `ValidateBaseline`.
6. **Setup scripts** -- Executes scripts from any folder in the `Setup` slot, before any object or table is touched. Sequential, run on every deploy, and the first error stops the deploy. See [The Setup slot](#the-setup-slot). Then, when the template folder holds a `DatabaseSettings.json`, applies the database settings it declares, still before the first object pass. Never checkpointed, so a resumed run applies them again. See [Server and Database Settings](../guide/13-server-settings.md).
7. **Objects, first pass** -- Executes the `Objects`-slot scripts whose text holds no `{{…}}` token (a script that needs a query token is held back), using the dependency retry loop. If `RunScriptsTwice` is enabled, runs a complete second pass to verify idempotency.
8. **Types and sequences** -- PostgreSQL deploys the template's declared enum types, domain types and sequences, in that order, since a domain can be over an enum; SQL Server and MariaDB their sequences. Before the tables, because a column can be of a domain or enum type and a default can call `nextval()` or `NEXT VALUE FOR`. Checkpointed as `EnumTypeQuench`, `DomainTypeQuench` and `SequenceQuench`.
9. **Add tables and columns** -- Parses `Tables/*.json` into session working tables for every later table step, then, in this order: refuses the deploy if another product owns a declared table (see [Table Ownership](#table-ownership)); on SQL Server neutralizes or refuses what the detected version cannot support (`DegradeUnsupportedFeatures`) and refuses a CDC change the capture-instance limit would block (`CdcPreflight`); checks each expression SchemaSmith has not recorded on a scratch copy (`ExpressionMapAdopt`, see [Expression change detection](#expression-change-detection)); and runs `MissingTableAndColumnQuench`, which renames tables and columns by `OldName`, creates missing tables and adds missing columns. Never checkpointed -- a resumed run repeats it to rebuild the session working tables. Skipped when `UpdateTables` is `false` or the template is index-only.
10. **Objects, second pass** -- Retries the token-free `Objects`-slot scripts, now that missing tables exist, then resolves the template's query tokens into every slot's scripts.
11. **Before scripts** -- Executes migration scripts from any folder in the `Before` slot. Sequential and tracked.
12. **Database toggles check** (SQL Server, only when the template has Before scripts) -- Decides whether the database has the Change Data Capture and Change Tracking its tables ask for, after the Setup and Before scripts so either can enable them. Without Before scripts this check runs inside step 9, before any table is created, which is still after the Setup scripts.
13. **ModifiedTableQuench** -- Drops tables removed from the product (their inbound foreign keys and temporal history first), elects tables for a [rebuild](configuration.md#rebuildpolicy), drops removed indexes, statistics and (PostgreSQL) exclude constraints, and on SQL Server and PostgreSQL removed foreign keys and check constraints, drops modified statistics and indexes that are not unique, alters existing columns, drops columns removed from the product, and converges table attributes (compression on SQL Server; engine, collation, comment, row format, encryption, compression, auto-increment seed and system versioning on MySQL and MariaDB). On SQL Server it also converges a ledger table's generated columns and view name (SQL Server 2022) and stamps table ownership. A modified key, constraint or unique index stays in force here and is replaced in step 17 or 23 (see [Changed Keys and Constraints](#changed-keys-and-constraints)). On SQL Server and PostgreSQL the views and routines it had to drop for a column change are queued for the after-tables object pass. See [Column Changes](#column-changes). Checkpointed as `ModifiedTables`.
14. **AfterTablesObjects pass** -- Executes `AfterTablesObjects`-slot scripts (triggers, DDL triggers, rules, post-table views, schema-bound modules) using the dependency retry loop, together with any `Objects`-slot script not yet applied -- including the ones steps 7 and 10 held back for a query token, whose values step 10 has since resolved.
15. **BetweenTablesAndKeys** -- Executes migration scripts from any folder in the `BetweenTablesAndKeys` slot. Sequential and tracked.
16. **Vector index rebuild** (MariaDB 11.7 and later) -- Drops a `VECTOR` index whose `M` or `Distance` changed, for step 17 to build again as declared.
17. **MissingIndexesAndConstraintsQuench** -- Adds computed and generated columns, (SQL Server) period columns and system versioning for temporal tables, missing indexes, statistics, defaults, check constraints and full-text indexes, and (PostgreSQL) exclude constraints and row-level security policies, and replaces modified primary keys, unique constraints, unique indexes, check constraints and exclude constraints. On MySQL and MariaDB it also drops check constraints removed from the product. On PostgreSQL the same step then applies declared descriptions (`DescriptionQuench`), replica identity (`ReplicaIdentityQuench`) and records table and index ownership. An index-only template runs `IndexOnlyQuench` here instead. On PostgreSQL the index and constraint work queued for [OnlineApply](configuration.md#onlineapply) runs after the procedure returns. Checkpointed as `IndexesAndConstraints`.
18. **Table features** (SQL Server) -- Converges declared index `Disabled` state (`IndexStateQuench`), FILESTREAM columns, Change Data Capture (`CdcQuench`, including a capture-instance rotation step 13 decided on) and Change Tracking, in that order, because each needs what the one before it created. Checkpointed as `TableFeatures`.
19. **Record expressions** -- Records what each expression-bearing object was applied with, so the next deploy compares against it. A failure here is logged and does not fail the deploy.
20. **AfterTablesScripts** -- On SQL Server and PostgreSQL, first takes off each changed foreign key the package's rows could meet; step 23 adds it as declared ([Rows a changed foreign key would refuse](#rows-a-changed-foreign-key-would-refuse)). Then executes migration scripts from any folder in the `AfterTablesScripts` slot. Sequential and tracked.
21. **Final object pass** -- Runs the `Objects`- and `AfterTablesObjects`-slot scripts not yet applied, with the final attempt's failures reported as errors.
22. **Table data delivery** -- Merges table data described by per-table `DataDelivery` blocks, ordered by foreign key dependencies. See [Table Data Delivery](#table-data-delivery). Then executes any hand-written scripts in the `TableData` slot using the dependency retry loop. Skipped when `DeliverData` is `false`. Checkpointed as `TableDataDelivery`.
23. **ForeignKeyQuench** -- Creates missing foreign keys and replaces modified ones (and on MySQL and MariaDB drops removed ones); after the data, so delivered rows satisfy them. In the same step: constraint enforcement and validation state (`ConstraintStateQuench`, SQL Server and PostgreSQL), and on SQL Server edge constraints (`EdgeConstraintQuench`, SQL Server 2019 and later) and the declared extended properties and descriptions of tables, columns, indexes, foreign keys and check constraints (`ExtendedPropertyQuench`). Checkpointed as `ForeignKeys`.
24. **Materialized views** (PostgreSQL), **scheduled events** (MySQL, MariaDB), **indexed views** (SQL Server) -- Deployed through the platform's procedure when the template declares any; an indexed view's carried permissions are put back here. Checkpointed as `MaterializedViewQuench`, `EventQuench` and `IndexedViewQuench`.
25. **Re-apply permissions** -- Puts back the grants captured off any module a script dropped and re-created. See [Preserved Permissions](#preserved-permissions).
26. **After scripts** -- Executes migration scripts from any folder in the `After` slot. Sequential and tracked.
27. **Stamp version** -- Executes `Template.VersionStampScript` if configured. Checkpointed as `VersionStamp`.

As the work unit ends, SchemaQuench reads and clears the change-audit rows its procedures wrote for the deployment summary, and on MySQL and MariaDB drops the session working tables.

When `UpdateTables` is `false`, the table steps -- 9, 12, 13, 16, 17, 18, 19 and 23 -- are skipped; scripts, data delivery and step 24 still run. When `IndexOnlyTableQuenches` is enabled on a template, steps 9, 12, 13, 18 and 23 are skipped and step 17 runs the platform's `IndexOnlyQuench` procedure instead, so the template manages only the indexes of tables it does not own.

---

## Quench Slots

SchemaQuench assigns every script folder to a quench slot that determines when the folder's scripts execute and how they are handled. The slot list is the same on every platform; the **default folders** vary by platform (see [Schema Packages -- Default Folders](schema-packages.md#default-folders)).

### Template quench slots

| Slot | Execution Style |
|------|-----------------|
| `Setup` | Sequential, every deploy |
| `Before` | Sequential, tracked |
| `Objects` | Dependency retry loop |
| `BetweenTablesAndKeys` | Sequential, tracked |
| `AfterTablesScripts` | Sequential, tracked |
| `AfterTablesObjects` | Dependency retry loop |
| `TableData` | Dependency retry loop |
| `After` | Sequential, tracked |

### The Setup slot

`Setup` is for what the objects and the later scripts rely on being in place first: a database option, turning on Change Data Capture or Change Tracking, a setting a view or a migration assumes. It runs after the helpers are deployed and the baseline is validated, and before the first object pass -- so nothing in the template has been touched yet. No default folder uses it; add one to `ScriptFolders` when you need it:

```json
{ "FolderPath": "Setup", "QuenchSlot": "Setup" }
```

A setting is state, not a migration, so `Setup` scripts run on **every** deploy: a value someone changed by hand is put back the next time the package deploys. That makes each script responsible for checking before it changes anything. Some changes refuse to repeat, and some are expensive even when the value is already right -- `sp_cdc_enable_db` fails on a database that already has CDC, and setting `READ_COMMITTED_SNAPSHOT` needs exclusive access to the database even to set the value it already has. Guard them:

> **SQL Server:**
> ```sql
> IF (SELECT is_cdc_enabled FROM sys.databases WHERE database_id = DB_ID()) = 0
>     EXEC sys.sp_cdc_enable_db;
> ```

> **PostgreSQL:** an extension a later function relies on, created only when it is absent:
> ```sql
> CREATE EXTENSION IF NOT EXISTS pg_trgm;
> ```

> **MySQL and MariaDB:** the event scheduler a declared event relies on, switched on only when it is off (a `SET GLOBAL` runs through a prepared statement so it can be made conditional):
> ```sql
> SET @ss_setup = IF(@@GLOBAL.event_scheduler = 'ON', 'DO 0', 'SET GLOBAL event_scheduler = ON');
> PREPARE ss_setup FROM @ss_setup; EXECUTE ss_setup; DEALLOCATE PREPARE ss_setup;
> ```

`Setup` scripts run once per database, and once per schema in a [schema template](#templatetargets). There is no retry: nothing in the template has run before them, so a script that fails will fail again, and the deploy stops at the first one. WhatIf lists them without running them, and a run resumed from a [checkpoint](#checkpoint-and-resume) skips the ones that already succeeded in it. Query tokens and `{{SchemaName}}` resolve in them as in any other script.

### Product quench slots

| Slot | Execution Style |
|------|-----------------|
| `Before` | Sequential |
| `After` | Sequential |

Product scripts run against the administrative connection, outside the per-database template loop.

**Sequential, tracked** -- scripts run in alphabetical order and are recorded in `CompletedMigrationScripts` so they only run once (unless marked `[ALWAYS]`).

**Sequential, every deploy** -- scripts run in alphabetical order on every deploy and are not recorded, so `[ALWAYS]` has nothing to add. The first script that fails stops the deploy; the ones after it do not run.

**Dependency retry loop** -- scripts are retried in rounds until all succeed or no progress is made. See [Dependency Retry Loop](#dependency-retry-loop). An `Objects` or `AfterTablesObjects` script that is unchanged since it last applied, and whose object the server still holds as it was left, is not re-run. See [Unchanged Object Scripts](#unchanged-object-scripts).

---

## WhatIf Mode

See exactly what SchemaQuench would do before it touches a single table. Set `WhatIfONLY` to `true` to perform a dry run. The rights a preview needs are in [Least rights for previews](#least-rights-for-previews). In WhatIf mode:

- **Validation scripts** execute normally (server validation, baseline validation).
- **SchemaSmith's own helper schema** is installed or updated on the target, as on a real run, so WhatIf needs the same permissions. None of your objects change.
- **Table quench procedures** run with `@WhatIf = 1`, generating the SQL that would be executed and logging it without applying changes.
- **Migration scripts** show detailed status for each script:
  - `Would APPLY: {script}` for scripts that haven't yet been tracked.
  - `Would SKIP (previously quenched): {script}` for scripts already recorded in `CompletedMigrationScripts`.
- **Object scripts** (Objects, AfterTablesObjects, Table Data) are logged but not executed.
- **Product Before/After scripts** are logged but not executed.
- **Version stamp scripts** (the template's and the product's) aren't executed; a log message indicates each stamp would occur.

**Console verbosity — `--WhatIfDetail`.** By default WhatIf prints one line per script (`Would APPLY: …` / `Would SKIP …` / `Would DELIVER …`), which is thorough but noisy on a large package. Pass `--WhatIfDetail:concise` to collapse each section into a per-category count (for example `12 would apply, 3 would skip`); `--WhatIfDetail:normal` (the default) keeps the per-script lines; `--WhatIfDetail:verbose` is reserved for future extra detail and currently matches `normal`. Two kinds of line are printed one at a time at every setting: a product `Before`/`After` script's `Would Quench` line and a `DataDelivery` block's `Would DELIVER` line. This affects only the **console** stream — the `SchemaQuench - Summary.md`/`.json` files always carry the full per-script listing regardless of the switch.

**Important limitation:** WhatIf shows the top level of changes, not the full cascade. Because nothing actually executes, WhatIf can't show ripple effects that depend on earlier changes having been applied. For example, if an object script drops an index, that script doesn't run in WhatIf mode, so the index still exists when WhatIf analyzes table changes -- meaning the table diff won't show the index as needing to be recreated. WhatIf is a confidence check, not a guarantee. It catches the majority of issues but the full deployment may produce additional changes that WhatIf couldn't predict.

### What WhatIf does and does not show

The gaps a dry run has are each explained where the feature is; this is the one list of them.

- **The top level only.** The cascade limitation above: a change that only exists once an earlier change has applied is not in the preview.
- **Helpers are installed.** Kindling runs as on a real deploy, so the target gets SchemaSmith's schema and procedures and the run needs the same [permissions](#permissions).
- **Table steps preview.** Every quench procedure runs with its WhatIf flag, logs the SQL it would run and records `would*` actions for the deployment summary -- the foreign-key, materialized-view, event and indexed-view steps included.
- **Object scripts are not tried.** The preview sends none to the server, so an error in a definition shows only at the deploy. When it lists one as `Would APPLY`, the log says so.
- **Scripts are listed.** Setup scripts are logged as `Would APPLY`, object and migration scripts as `Would APPLY` or `Would SKIP`, table-data scripts as `Would DELIVER` and product scripts as `Would Quench`. Template query tokens are not resolved, so an object script that uses one is always previewed as would-apply, never as unchanged; a migration script is matched by its path instead, so one already recorded is still previewed as a skip. Product query tokens are resolved, as on a real run. Setup scripts and the version stamps are named, not run.
- **Unchanged is a skip.** The stamps are read and a script that would not re-run is reported `SKIP (unchanged)`; nothing is recorded. See [Unchanged Object Scripts](#unchanged-object-scripts).
- **Deliveries are decided.** Delivery gates are evaluated and each delivery is reported as it would run or be skipped. What SchemaQuench itself refuses in a content file, the preview refuses too, with exit code `2`: a row without its key, a value a delivery cannot write, a binary value that is not Base64, a time with an offset for a column without a time zone. It warns, and goes on, where the stored rows or a script of the same run can still decide: two rows of one key, a row that matches several different ones, a deleted row that is still referenced, a character that its column lacks. What only the server can tell shows at the deploy: text longer than its column, a number out of range, a value that a key or a check of the table refuses ([Refused rows](#refused-rows)). See [Gated deliveries and variants](#gated-deliveries-and-variants).
- **No copy check on MySQL.** The scratch-copy comparison of an expression SchemaSmith has not recorded is skipped on MySQL and MariaDB, where the copy would be a real table, so such an expression previews as a change there. See [Expression change detection](#expression-change-detection).
- **No mode on MySQL rows.** A MySQL or MariaDB preview row carries no `OnlineApply` `mode`, because only the engine can say which form it accepts. See [objectChanges](deployment-summary-report.md#objectchanges--what-actually-changed).
- **Renames preview approximately (SQL Server, PostgreSQL).** A preview of a column rename may list an index, check or computed column that depends on the column more than once, and a computed column that is itself renamed previews as a rename where the real run drops it and adds it again. A package that renames table `A` to `B` and also declares a new table `A` previews the two as one table with both tables' columns. The real run is not affected.
- **Refusals still fire.** What the real run would refuse, the preview refuses: a table [another product owns](#table-ownership), a [rebuild](configuration.md#when-schemaquench-refuses) of a temporal, CDC, change-tracked, replicated or ledger table (SQL Server), a published, inherited or partitioned one (PostgreSQL) or a system-versioned one (MariaDB), a partitioned table due for drop by absence, a `DataDirectory` move or removal of `IsSystemVersioned` (MySQL, MariaDB), an Always Encrypted change, a CDC change a change table cannot take, and a column change blocked by a dependent the package does not declare. The exceptions are the MySQL rename refusal in [Column Changes](#column-changes), which runs only on a live deploy; on MySQL and MariaDB, a missing index under a foreign key that references a table the template does not declare, or one that gains or renames a column in the same run; and what the stored rows decide. **What the package, the server or the account decides ends the preview with exit code `2`, after everything is listed; what the stored rows decide is only a warning, `Would refuse …` or `The deploy would fail`, because a script of the same package may correct them first.** The preview does not look for rows that would stop a new unique index, a new foreign key, a new check or a column made `NOT NULL` (on SQL Server it does for a column whose change takes its key off or runs online): it lists the change and says nothing of the rows, and the deploy fails on them.
- **Nothing is created.** A database `CreateIfMissing` would create is reported, not created, and its work units do not run: each logs one line saying every object the template declares would be created. See [CreateIfMissing](#createifmissing).
- **Ownership not stamped.** Ownership rows and markers are a real write, so the preview skips them; on SQL Server the extended-property statements are printed instead. See [Table Ownership](#table-ownership).
- **No map is recorded.** Nothing is recorded and anything the scratch-copy check verified is put back at the end of the run.
- **Nothing is checkpointed.** A preview neither records progress nor reads or removes the checkpoint files, so a failed deploy's resume point is still there after you preview it. See [WhatIf and checkpoints](#whatif-and-checkpoints).

### Debug SQL output

With `WriteDebugSql` on (or the `--WriteDebugSql` switch), SchemaQuench writes the SQL of each step it runs -- the table, index, foreign-key and view quench calls, and any script that fails -- to `.sql` files in `ArtifactPath` (default: the working directory), named `SchemaQuench - <step> <server>.<database>.sql`. It is off by default, and a failure says how to get the file. The files hold real values, for local debugging only; a run removes its own when it finishes cleanly and the previous run's for its targets when it starts. See [Debug SQL files](configuration.md#debug-sql-files).

### When to use WhatIf

Reach for WhatIf while you're debugging a tricky deployment or while you're still building confidence with the tooling. Inspect the generated SQL, confirm the changes match intent, then run for real. Once you trust the package and the pipeline, direct quenches are the normal mode -- WhatIf isn't a required gate on every deployment. To ask only whether a target still matches its package, with an exit code a pipeline can act on, use a [drift check](#drift-checks).

---

## Drift Checks

Does each target still match its package? `--Drift` answers that and changes nothing: it runs the deploy's own
decisions as a preview and reports whether the plan is empty. The rights it needs are in
[Least rights for previews](#least-rights-for-previews).

```bash
SchemaQuench --Drift
```

| Exit code | Meaning |
|---|---|
| `0` | No drift: a deploy with these settings would change nothing on any target. |
| `5` | Drift: a deploy would change something on at least one target. |
| `2` | A target failed, so it could not be checked at all, which wins over `5`. |

`1` still means a target lacks a feature the package declares, or that a check the preview needed could not be made on a target (a `notChecked` row): nothing counted there is not a clean answer, so that target's `status` is `unverifiable`, the last line says how many targets could not be checked in full, and the run does not exit `0` (drift on another target still exits `5`). `--ExitNonZeroOnWarning` still turns only a `0` into
a `1`, so a pipeline can tell drift from a warning. `--Drift` with `--WhatIf` (or `WhatIfONLY`) is refused: they ask
different questions.

### What counts as drift

Drift is a change the deploy would make with the same settings -- not every way the database differs from the package.
A table the package dropped, under `DropTablesRemovedFromProduct: false`, is not drift, because a deploy would leave it.

- **Counted:** every table, column, index, constraint, key, sequence, type, CDC, change-tracking and temporal change
  the preview would make (`wouldCreate`, `wouldModify`, `wouldRebuild`, `wouldDrop`), and every object script whose
  [stamp](#unchanged-object-scripts) says it changed, or whose object is missing.
  A database the deploy would create, and a server or database setting with `Fix: true` it would change, count too;
  a server setting counts on every target on that server.
- **Reported, not counted:** a run-once migration not yet run (`pendingMigrations`) -- this release is not deployed
  yet; an object script never stamped, so whether it changed cannot be said (`unverifiable`); and a drop
  [`PreventDrop`](configuration.md#preventdrop) kept (`extra`). An `unverifiable` target is logged as a warning, since nothing counted is not the same as matching: it exits `0`, or `1` under [`--ExitNonZeroOnWarning`](configuration.md#exit-codes).
- **Left out:** Setup scripts, data delivery and the version stamp, which act on every deploy by design, and scripts
  that run every deploy (`[ALWAYS]` and product Before/After scripts, and an object script that can never be
  [stamped](#unchanged-object-scripts), such as one in a folder declared without an `ObjectType`).

**Narrowing it -- `--DriftFailOn:<list>`.** A comma list of actions (`create`, `modify`, `drop`) and object types
(`table`, `column`, `index`, `constraint`, `foreignKey`, `statistic`, `xmlIndex`, `fullTextIndex`, `sequence`,
`domainType`, `domainConstraint`, `enumType`, `enumValue`, `temporal`, `changeDataCapture`, `changeTracking`,
`database`, `schema`, `indexedView`, `materializedView`, `event`, `period`, `partition`, `policy`, `edgeConstraint`, `serverSetting`, `databaseSetting`, `modules`, `migrations`). A change counts
when its action and its type are both listed; each side defaults to all, except `migrations`, which counts only when
named. The default is `create,modify,drop`: every type but `migrations`. (`create,modify,drop,modules` means the same.) `modules` is every object script,
and with them the views, functions, procedures, triggers, rules, publications and security policies a table change has
to take down and put back. `--DriftFailOn:drop` gates on removals only;
`--DriftFailOn:migrations` fails a target whose release is not deployed yet. An unknown word stops the run, exit `2`.

### Checking some tables

A whole-template check reads every table and runs every script's comparison. When the question is about a few tables,
name them, and `--Drift` or `--WhatIf` checks those and nothing else:

```bash
SchemaQuench --Drift --Tables:dbo.Orders,dbo.OrderLines
```

The same list goes in the settings as `"Tables": ["dbo.Orders", "dbo.OrderLines"]` in the `Target` section, or as one
comma list in `SmithySettings_Target__Tables`; the command line replaces the setting.

- **Naming a table.** As the package declares it: `Name`, or `Schema.Name` (`{{SchemaName}}.Name` for a schema
  template's table, never a tenant's schema; narrow the tenants with [`Target:Schemas`](#target), which applies
  alongside). A name alone matches that table in every schema and template. Write a name that holds a dot, comma or
  space in the engine's own quotes: `[odd.name]` on SQL Server, `"odd.name"` on PostgreSQL, `` `odd.name` `` on MySQL
  and MariaDB, whose tables have no schema to name. A comma inside quotes does not split the command-line list. On
  PostgreSQL quote each name, never the whole list: a value wrapped whole in double quotes is one quoted name, as in
  SQL. Where the shell makes quoting awkward, use the setting, whose entries are read exactly as written. A schema
  template's table may be written `{{SchemaName}}.t` or with either part quoted; all name the same table. An exact
  spelling wins; with none, case is ignored, so `orders` names both `Orders` and `ORDERS` when the package has no
  `orders`.
- **What is checked.** The named tables: their columns, indexes, constraints, keys and table features (CDC, change
  tracking, temporal). The checks that guard every run still run first -- the product's `ValidationScript` and
  baseline check, query tokens, each template's `BaselineValidationScript`, and that the account can see each named
  table in full (a target where it cannot stops with exit `2`, naming the table) -- and nothing else: no Setup, Before,
  After or object script, no run-once migration, data delivery, server or database setting, view, sequence or type,
  and no other table. The tables left out are neither reported nor counted, and are never read as dropped from the
  package, whichever template declares them. One exception: a foreign key an interrupted rebuild set aside and never
  put back is reported whichever table it is on, since the target is missing it whatever was asked.
- **Something a named table depends on.** A table whose column is of a type a script makes, or that sits in a
  partition scheme or filegroup, is compared as declared against what the target holds. Whether that type or scheme
  matches the package is not checked: run without `--Tables` for that.
- **Reading the result.** The exit codes are those above, counted over the named tables. The
  [deployment summary](deployment-summary-report.md#run)'s `run.tableScope` lists the tables checked, and `Summary.md`
  and the console say `Scoped to N table(s)`, so a scoped run is never read as the whole template matching. A template
  with no table in the list is not run.
- **Refused, exit `2`:** a deploy carrying the setting, before anything connects (a deploy always applies the whole
  template); and an entry that names no table in the templates in scope, before any database is compared, naming the
  entry. A refused run's `run.tableScope` holds the entries as given.

### How it reads the targets

The first line of the run says which tier ran and why.

| Tier | When | Engines | What the target sees |
|---|---|---|---|
| 0 | `KindleTheForge: false` | All four | Nothing that stays: the run's own audit rows, and what a [WhatIf](#whatif-mode) run writes and puts back. The helpers already there answer, after a check that they are this build's: missing, out of date or unreadable fails the target, exit `2`, as does a current stamp over routines that are not all there. Unreadable is a kindle stamp table with no stamp in it, which a schema-only copy of a database leaves; it could hold an older release's helpers, so it is not trusted. |
| 1 | Kindling on | SQL Server, PostgreSQL | Nothing. Everything -- the kindle included -- runs on one connection in one transaction that is always rolled back. |
| 2 | Kindling on, `Target:DriftHelperDatabase` set | MySQL, MariaDB | Nothing. The helpers are kindled into that database, the target's ownership, stamps, run migrations and expression map are copied into it, and the target is read from there. |

MySQL and MariaDB commit DDL on their own, so they have no tier 1: with kindling on and no helper database, `--Drift`
is refused, naming both ways out. The helper database must exist and the drift account must own it; SchemaQuench does
not create it. Name it with `"DriftHelperDatabase"` in the `Target` section or `SmithySettings_Target__DriftHelperDatabase`.

**Rights.** Tier 0 needs read access and the rights a [WhatIf](#whatif-mode) run needs on SchemaSmith's own tables; on SQL Server the scratch-copy check of an [expression](#expression-change-detection) SchemaSmith has not recorded also needs `CREATE TABLE` and `ALTER` on the table's schema, and without them such an expression counts as drift.
Tier 1 needs the rights of a deploy, since the kindle runs before it is rolled back. Tier 2 needs read access to the
target and ownership of the helper database. Every routine in a helper database runs with the drift account's own rights,
whoever kindled it, so the check reads only what that account may read. It must be able to read every declared table in
full: when the target has helpers of this build, they count each table's columns; otherwise the account must hold `SELECT`
on the target database (or wider, directly or through a role) or on each declared table, and a grant on some columns does
not count. A target where that cannot be shown is not reported as matching: the check stops, naming the tables and the
grant. A table's tablespace and data directory are read from InnoDB's own catalog, which needs `PROCESS`; on MySQL,
without it, they are read from `SHOW CREATE TABLE`, which needs only a right on the table (MariaDB lists the data directory
in `INFORMATION_SCHEMA` and has no general tablespaces). A table whose placement neither can show stops the check, naming
the table, rather than compare what it could not read.

**Locks.** A tier-1 check kindles inside the transaction it rolls back, so it holds SchemaSmith's own helpers and
tracking tables until then, and tier-1 targets of one database run one at a time. What it can wait on is those same
objects held by another session: a deploy, or another check, on that database. A row lock on one of your tables does
not hold it up, since the check reads your tables and changes none of them. With `Target:LockTimeoutSeconds` unset, a
tier-1 check waits at most `10` seconds an attempt, and after `Target:ContentionRetryAttempts` attempts fails that
target with exit code `2` rather than hanging. Targets sharing a helper database take turns too.

### Reading the result

On the console, each template gets one line per distinct plan rather than the detail of every target -- a fan-out to
50 tenants that all need the same change says so once (`Tenant: drift, plan a41c… on 48 of 50 target(s)`), and names
the targets that differ. Two tenants share a plan when they need the same changes, with the schema name set aside. The
[deployment summary](deployment-summary-report.md#drift) has the verdict per target, every counted change, and the
plan groups.

### Limits

- **The top level only,** as for WhatIf: a change that exists only once an earlier change has applied is not seen.
- **Expressions on MySQL.** An expression SchemaSmith has not recorded is compared on a scratch copy on SQL Server and
  PostgreSQL; on MySQL and MariaDB the copy would be a real table, so such an expression counts as drift until a deploy
  records it.
- **Read-only targets** fail the check, exit `2`, even with `SkipIfReadOnly`: skipping would read as no drift.
- **The change audit must be readable.** A target whose audit cannot be read fails rather than report no drift.

## Pre-Flight Diagnostics

You don't have to quench to know whether your configuration is ready. The two CLI switches documented here run targeted diagnostic passes against a live server and exit before touching any schema — so you can validate connectivity, version constraints, and per-environment target rosters as early as your pipeline allows, without deploying a single byte.

They are the connection-based members of a larger pre-flight family. The third read-only switch, [`--Validate`](validate.md), needs no server at all — it lints the package straight from the files on disk, so it runs on every commit rather than only when a database is reachable. See [The pre-flight gate family](validate.md#the-pre-flight-gate-family) for how the four gates layer.

### --TestConnection

```bash
SchemaQuench --TestConnection
```

Opens a connection to every configured server (primary plus any `Target:SecondaryServers`), runs a platform-appropriate liveness query, and validates that each server meets the product's declared `MinimumVersion` floor (if one is set). Nothing is deployed. No schema is read, no helper procedures are installed, no migration scripts are touched.

Use this in your pipeline's readiness check before you commit to a full deployment window — catch a bad connection string, a firewall rule that didn't propagate, or a server below your version floor before the quench itself begins.

**What it validates:**
- Connects to every configured server
- Detects duplicate servers in the configured list
- Enforces the product's `MinimumVersion` floor against every server's detected version

**Exit codes:** `0` on pass, `2` on any connection failure or version violation.

### --PreviewTargets

```bash
SchemaQuench --PreviewTargets
```

Everything `--TestConnection` does, plus a read-only per-template report of the databases and schemas the deployment would target. For each template in scope, the report lists every `(database, schema)` work unit that would run — exactly what the full quench would touch, without touching any of it.

This is the right tool before a large fan-out deployment, before onboarding a new environment, or any time you want human eyes on the scope before committing to the run.

The preview respects the same `Target` filters and `TemplateTargets` overrides a real deployment would use. What it shows is what the quench would actually do.

**What it shows:**

```
Template: TenantWorkspace [required]
  db: acme_prod
    schemas: acme, acme_reporting
  db: globex_prod (would be created)
    schemas: globex
```

**Read-only guarantee:** The preview never provisions databases or schemas and never deploys DDL. A database entry labeled `(would be created)` means `CreateIfMissing: true` is configured for that entry in `TemplateTargets` and the database does not yet exist on the server — the preview reports the intent without acting on it.

**RequireAtLeastOneTarget enforcement:** If a template has `RequireAtLeastOneTarget: true` and the discovery or filter produces zero targets, the preview fails with a `FAIL` result and exit code 2 — the same enforcement that applies at quench time, caught here before any deployment begins.

**Exit codes:** `0` on pass (all required templates have targets), `2` on any connection failure, version violation, or required-template match failure.

> **Tip:** Use `--PreviewTargets` to spot-check `TemplateTargets` configuration for a new environment before its first deployment. When the preview shows the right databases and schemas, the quench will target exactly those — nothing will surprise you at run time.

> **Note:** Neither switch performs WhatIf analysis (no SQL generation, no schema diff), and neither inspects the package's contents — that's [`--Validate`](validate.md)'s job. They validate connectivity and enumerate targets only. For a preview of the structural changes a quench would make, use `WhatIfONLY: true` — see [WhatIf Mode](#whatif-mode).

---

## Partial-Package Deployments (Data Fixes)

A data fix is a deployment of a *deliberately partial* schema package -- usually a handful of migration scripts that correct a specific production issue -- rather than a full release. SchemaQuench supports this as a first-class mode through four configuration flags that flip together, called the **datafix profile**.

The distinction matters because several SchemaQuench behaviors are correct for a full release and wrong for a partial package. A full release treats the package as the complete truth of what the database should look like: tables not in the package get dropped, migration tracking records with no matching script get pruned, helper infrastructure gets redeployed. A data fix does the opposite -- it runs only what's in the partial package and leaves everything else alone.

### When to reach for a data fix

- **Data backfills** -- Populate a new NOT NULL column's values, backfill a computed column, correct values that shipped wrong in a prior release.
- **Compliance scrubs** -- Redact or delete data to meet a GDPR, HIPAA, or PCI deadline without waiting for the next release.
- **Emergency indexes** -- Add an index to stop a query from timing out in production when you can't wait for the next full release cycle.
- **Re-seeding reference tables** -- Restore a reference table that got clobbered by a bad manual change.
- **Targeted data repairs** -- Fix a specific row, reset a stuck workflow state, correct a foreign-key orphan.
- **Permissions-constrained deployments** -- Run data-only changes in an environment where the deployment user lacks DDL permissions.

### How a data fix differs from a regular release

| Dimension | Regular release | Data fix |
|-----------|-----------------|----------|
| Package content | Full product (tables, objects, DataDelivery, all migration scripts) | Partial (usually just migration scripts) |
| Package semantics | Complete truth -- database reconciles to match | Surgical -- only what's in the package executes |
| Table changes | Added, altered, dropped to match the package | No structural changes |
| Migration tracking | Recorded and pruned to match the package | Not recorded; prior tracking preserved |
| Infrastructure | KindleTheForge runs to sync helper procedures | Skipped -- runs on the helpers the last full release installed, unchecked |
| Rerun-ability | Tracked scripts skip; `[ALWAYS]` always runs | Every script runs on every invocation |
| Permissions needed | DDL + data | Data-only in most cases |
| Typical cadence | Scheduled release train | On-demand, between releases |

### The datafix profile

```json
{
  "KindleTheForge": false,
  "UpdateTables": false,
  "DropTablesRemovedFromProduct": false,
  "TrackRunOnceMigrations": false
}
```

Each flag addresses a specific assumption that full-release mode makes and a data fix has to turn off:

- **`KindleTheForge: false`** -- Skip redeployment of SchemaSmith's helper procedures and tracking table. The infrastructure is already in place from the most recent full release; a data fix doesn't need to touch it. Also reduces the DDL permissions the deployment user needs. With `UpdateTables` off too, the helpers' version is not checked (the check, and why a data fix skips it, are under [When to set false](#kindletheforge)), so deploy once with kindling on after upgrading the tools, before the next data fix. One known limit if you don't: a data fix that carries object scripts calls `CapturePermissions` and `ReapplyPermissions` to carry a module's grants across its drop and recreate, and on MySQL and MariaDB the copies an earlier version (2.8.0 and before) installed write a grantee whose user or host name holds a backslash incorrectly, so that grant is not put back.
- **`UpdateTables: false`** -- Skip the table-quench phase entirely. The partial package doesn't contain table JSON; this flag stops SchemaQuench from interpreting their absence as "drop everything." Combined with `DropTablesRemovedFromProduct: false`, it closes both paths to unintended structural changes.
- **`DropTablesRemovedFromProduct: false`** -- Tables not in the partial package must not be dropped. A template with no table JSON runs no table step, so it drops nothing whatever this flag says; keep the flag `false` anyway, so the profile still holds when a table file is added to the package, and so the run does not warn about the tables it leaves.
- **`TrackRunOnceMigrations: false`** -- Don't record migration script execution in `CompletedMigrationScripts`, and treat every script as if it carried `[ALWAYS]`. Data fixes often need to run more than once (the first run didn't quite land, the fix needs to be re-applied after data drift), and tracking would prevent that. This also forces `PruneObsoleteMigrationTracking` off regardless of its configured value, which protects the tracking records from prior full releases from being deleted by a partial package's pruning pass.

The four flags are a *profile*, not a menu -- mixing partial-package intent with full-release reconciliation is how tracking records get corrupted or tables get dropped by mistake. Flip all four together.

### Patterns that pair well with data fixes

- **[Checkpoint and resume](#checkpoint-and-resume)** -- When a datafix touches a large dataset and may need to be retried after a connection drop or server restart, enable resume so the fix picks up where it left off instead of re-running completed work.
- **Slot choice** -- Even in a partial package, the migration script's slot still determines *when* in the deployment sequence it runs relative to the (skipped) table-quench phase. The four sequential, tracked migration slots -- `Before`, `BetweenTablesAndKeys`, `AfterTablesScripts`, and `After` -- are the usual homes for data fixes. The slot is a namespacing and timing signal; the fact that a data fix typically has no tables to run *between* doesn't change the ordering contract.

A data fix should not carry `DataDelivery` blocks or table JSON. If your fix is "re-seed this reference table," the right shape is usually a migration script that does the seeding imperatively (or calls a stored procedure that does), not a DataDelivery block in what would then stop being a partial package.

---

## KindleTheForge

Before SchemaQuench can shape your database, it needs its tools in place. KindleTheForge deploys the SchemaSmith infrastructure to each target database. The infrastructure includes a per-platform set of helper functions, modular table-quench procedures, the indexed view or materialized view procedure where applicable, the reverse-engineering procedures used by SchemaTongs, and the `CompletedMigrationScripts` tracking table.

KindleTheForge runs on every quench, but the install itself is **version-stamped and self-skipping**: SchemaSmith records a content-hash stamp of the helper objects in each target database and the call returns immediately when the stamp matches the current tooling — so a normal deployment pays the install cost only when the tooling actually changes. In a normal release pipeline, always leave this `true`. See [`ForceReKindle`](#forcerekindle) for the override that re-installs unconditionally.

On MySQL and MariaDB the helper tables, and the temporary tables a deploy works in, are created `ROW_FORMAT=DYNAMIC` whatever the server's `innodb_default_row_format`, because several of their keys index a column wider than the 767 bytes `COMPACT` and `REDUNDANT` allow. MySQL 5.7 and MariaDB 10.2 with `innodb_large_prefix` turned off hold `DYNAMIC` to 767 bytes too, and kindling stops with "Specified key was too long"; turn it back on (its default) before deploying.

**When to set false:** Partial-package datafix deployments flip this off along with the rest of the datafix profile. A deploy with it off runs on the helpers an earlier deploy installed, so the database must have been deployed to with it on at least once; a database that never was stops with exit code `2` and `KindleTheForge is false, but <database> has never been kindled`. See [Partial-Package Deployments (Data Fixes)](#partial-package-deployments-data-fixes) for the full profile and the reasoning behind each flag.

**The helpers are checked when the run will use them.** With it off, a run that reads through the helpers -- a [drift check](#drift-checks), or a deploy or [WhatIf](#whatif-mode) with `UpdateTables` on -- first compares each database's kindle stamp with this version's. Helpers that are missing, out of date, unreadable (the stamp table is empty, as a schema-only copy of a database leaves it), or listed as current while some of their routines are missing (a copy that took the tables and not the routines, such as `mysqldump` without `--routines`) stop that target with exit code `2` before any object in the database is changed, and say which and what to do. Out of date means another version kindled them, or this one under other settings: the stamp also covers, on SQL Server, `UnsupportedFeaturePolicy` and `Target:CompatEncoding` ([Configuration](configuration.md)) and, on MySQL and MariaDB, the session's `sql_mode`, so a run without kindling has to use the settings the last kindle used.

```
KindleTheForge is false, but the SchemaSmith helpers in Shop are not the ones this version kindles with these settings (found 8340dba472bd…, this version expects e88c6692c7f7…). A deploy on them could fail partway or change the wrong thing, so no object in Shop was changed. Deploy once with KindleTheForge on (or with --ForceReKindle) using this version and these settings, then run again.
```

Without the check, a newer SchemaQuench on an earlier version's helpers could commit an early step (a new column) and then fail on the next, leaving the deploy half applied. A data fix (`UpdateTables` off) is not checked: it calls almost none of the helpers, and the [least-privilege data fix account](datafix-role-grants.md) has no read on the stamp. The check is per database: product-level Before scripts and server settings ([Deployment Execution Flow](#deployment-execution-flow)) run before any database is checked, so they have already run when a target is refused, and so has creating a schema template's missing schema when it is set to create it.

**After upgrading the tools,** run one deploy with kindling on (or with `--ForceReKindle`) to each database, with the settings the later runs use, before a run with it off. A pipeline whose deploys or previews turn kindling off otherwise stops at the first run after the upgrade, changing no object.

### Least rights for previews

With `KindleTheForge` false, a [WhatIf](#whatif-mode) or a [drift check](#drift-checks) runs on the helpers already in each database and changes no object; on SQL Server and PostgreSQL it can build a scratch copy of a table to check an expression, and on PostgreSQL it records that check in SchemaSmith's expression map and removes it again. The account needs to read the database and SchemaSmith's tables and run its routines, plus what the table below lists. Measured by removing each right in turn.

| Engine | Reading | Beyond reading, for `--WhatIf` and `--Drift` |
|---|---|---|
| SQL Server | `db_datareader`, `VIEW DEFINITION` and `EXECUTE` on the database | `CREATE TABLE` on the database and `ALTER` on each schema that holds a declared table, for the scratch copy that checks an expression declared in another spelling than the engine stores (see [Expression change detection](#expression-change-detection)); without them such an expression is compared as text, so a table built outside SchemaSmith can read as drift (exit code `5`). With these rights the preview creates a scratch table, and drops it, in that schema: the account can create and alter tables there, as a deploying account can |
| PostgreSQL | `CONNECT`; `USAGE` and `SELECT` on the schemas, `SchemaSmith` included; `EXECUTE` on SchemaSmith's routines | `TEMPORARY` on the database, `INSERT` on `"SchemaSmith"."ChangeAudit"`, and `INSERT`, `UPDATE` and `DELETE` on `"SchemaSmith"."ExpressionMap"`: an expression verified on a scratch copy is recorded for the run and put back at its end; without them the run fails (`permission denied for table ExpressionMap`), or without `DELETE` leaves the row behind. What this table holds decides what a deploy treats as unchanged, so an account that may write it is to be trusted like a deploying account on that point |
| MySQL, MariaDB | `SELECT`, `SHOW VIEW` and `EXECUTE` on the database | `CREATE TEMPORARY TABLES` on the database, and `INSERT` on `SchemaSmith_ChangeAudit` and `SchemaSmith_StatusMessages` |

On SQL Server and PostgreSQL there is no read-only way to run these checks today: a helper database (`Target:DriftHelperDatabase`) is for MySQL and MariaDB only, and a drift check with kindling on runs in a transaction it rolls back, which leaves nothing behind but needs the rights of a deploy.

**Object scripts in a preview or drift check on MySQL and MariaDB.** Whether a routine, trigger or event script changed is read from the object's definition, so the account needs, beyond the row above, `TRIGGER` and `EVENT` on the database and, for a routine it did not create, global `SELECT` (MySQL 8.0.20 and later: `SHOW_ROUTINE`; MariaDB: `SELECT` on `mysql.proc`). An account without them reads such scripts as missing, so a drift check reports drift (exit code `5`) where there is none. Events declared in JSON need `EVENT` as well; without it a preview or drift check of a package that declares any stops with exit code `2` and names the privilege. Narrower accounts are not supported for these checks yet.

On MySQL and MariaDB a deploy with `KindleTheForge` false needs the rights its changes take (`ALTER`, `CREATE`, `DROP`, `INDEX`, `REFERENCES`, as the package calls for), and beyond them `CREATE TEMPORARY TABLES` on the database, `SELECT`, `INSERT` and `DELETE` on `SchemaSmith_ChangeAudit` (the procedures read it during the work and delete from it), `SELECT`, `INSERT`, `UPDATE` and `DELETE` on `SchemaSmith_ProductOwnership` (`DELETE` too on an ordinary deploy: a table's stale ownership rows are cleared before it is created), `SELECT`, `INSERT` and `DELETE` on `SchemaSmith_PendingIndexSwaps` (the indexes the deploy is about to replace) and on `SchemaSmith_RebuildSetAsideForeignKeys` (the foreign keys it takes off), and `INSERT` on `SchemaSmith_StatusMessages`. A deploy without one of these is refused before it changes anything, naming the grant (a preview or drift check is not refused for want of the ownership rights). On `SchemaSmith_StatusMessages` the run also reads and deletes its own rows: without `SELECT` the progress lines are lost, with a warning, and without `DELETE` they are left in the table. A deploy that re-creates a procedure, function or view that others hold rights on also needs to be able to give those rights back: the grant option on the database (`GRANT GRANT OPTION ON db.*`), since a grant option on the routine alone does not survive the drop. Without it the script applies, its grants are not put back, and the run fails (exit `2`), listing each grant to put back by hand. On MySQL 5.7.16 to 5.7.22 and MariaDB 10.2.13 to 10.2.16 it fails so even with the grant option, because those versions give the account that creates a routine no right on it: run the listed grants as an account that holds the rights, or see [the datafix account's rights](datafix-role-grants.md#mysql-and-mariadb) for the database-wide alternative and what it reaches. On MySQL 8.0.16 and later, one that re-creates a routine whose definer holds `SYSTEM_USER` (`root`, for one) needs `SYSTEM_USER` itself. SchemaSmith's routines that change a database run with the deploying account's own rights, so these are the account's to hold. An account that cannot see every table and column the package declares on a table already in the database is refused before anything is compared, naming the tables it cannot fully see.

An account without the temporary-table right is told so before the table work starts. On PostgreSQL a preview by such an account also logs that it could not record the expression map; the preview's result is unaffected.

---

## ForceReKindle

Default `false`. SchemaSmith records a content-hash stamp of the helper procedures and tables it installs in each target database. On every subsequent run it compares the stamp to the current tooling and **skips the re-install when nothing has changed**, so a normal deployment pays the helper-install cost only when the tooling actually moves. `ForceReKindle` overrides that skip and re-installs the helper objects unconditionally — handy after a manual edit to the helpers, when diagnosing a deploy problem, or any time you want a known-good baseline regardless of stamp state.

Set it in `SchemaQuench.settings.json`, or pass `--ForceReKindle` on the command line (presence enables it, no value needed). When both are present the CLI switch wins.

> **Tip:** Forcing a re-kindle is safe to run concurrently. SchemaSmith serializes the helper re-install per database with a session lock, so parallel deployments don't collide even when every one of them is forcing.

> **Tip:** If you can't change the configuration or CLI invocation but still need a re-kindle, dropping the `SchemaSmith.KindleStamp` marker table (or `SchemaSmith_KindleStamp` on MySQL and MariaDB) has the same effect — the gate sees the missing stamp on the next run and re-installs.

---

## What SchemaSmith Installs In Your Database

SchemaQuench does its comparing and changing from inside the target: the procedures that read the catalog, work out the difference and run the DDL live in the database they deploy to, beside a handful of tables that remember what was applied. That is what lets a DBA read every statement the tool can issue with the engine's own tools, and it is what a database carries once SchemaSmith has deployed to it. This section is the inventory -- where it lives, what each piece holds, when it is installed, and how to take it all out again.

**Where it lives.** On SQL Server and PostgreSQL, a schema named `SchemaSmith`, created on the first kindle if it is absent, holds everything. MySQL and MariaDB have no schema inside a database, so every object sits in the target database itself with a `SchemaSmith_` prefix. Nothing is installed outside the databases being deployed to and, because SchemaTongs kindles the same set before it extracts, the databases being extracted from (a read-only source is checked, not written). The admin database (`master`, `postgres`, `information_schema`) only ever runs your product scripts and discovery queries.

**The tables.** Ten on SQL Server, nine on PostgreSQL, ten on MySQL and MariaDB:

| Table | What it holds |
|---|---|
| `KindleStamp` | One row: a hash of the helper scripts as installed. Compared at the start of every quench to decide whether kindling has anything to do. |
| `CompletedMigrationScripts` | The run-once record: one row per migration script that has applied, per product, template and tenant schema. See [Migration Script Tracking](#migration-script-tracking). |
| `ScriptStamp` | For each object script that applied, a hash of its text and a hash of the engine's rendering of the object it created, so an unchanged script is not re-run. See [Unchanged Object Scripts](#unchanged-object-scripts). |
| `ExpressionMap` | For each check, computed or generated column, default or predicate SchemaSmith applied: the text you declared, the text the engine stored, and the engine version (and compatibility level) at the time. On PostgreSQL also each check or foreign key a deploy added `NOT VALID` and has not validated yet, and on SQL Server and PostgreSQL each foreign key a failed deploy [put back over rows that break it](#rows-a-changed-foreign-key-would-refuse). See [Expression change detection](#expression-change-detection). |
| `ProductOwnership` | Which product owns a table, index, materialized view or event (and, on PostgreSQL, which template; on MySQL and MariaDB the template is recorded for a scheduled event and left empty for tables and indexes), and the table's sticky `PreventDrop` marker. On SQL Server only memory-optimized tables are recorded here, by product alone; everything else carries its ownership as an extended property. See [Table Ownership](#table-ownership). |
| `ChangeAudit` | A working queue, not a history: each procedure writes a row per object it changed (or, under WhatIf, would change) tagged with its session id, and SchemaQuench reads and deletes its own session's rows at the end of each work unit to build the [deployment summary](deployment-summary-report.md). Rows a session that died left behind are discarded at the start of the next run that reuses its id. Two runs leave their rows: a drift check reads without deleting (inside its transaction they are rolled back with it; on the helpers already there, with `KindleTheForge` false, they stay), and an account without `DELETE` on the table cannot delete them. Rows left behind are never read as another run's: each run reads only the rows written after it started. |
| `DeploymentHistory` | One row per deployment of a template to the database: when, from what, by whom and how it ended. See [Deployment Record](#deployment-record). |
| `RebuildSetAsideForeignKeys` | During a [table rebuild](configuration.md#rebuildpolicy), the foreign keys other tables hold against the table, set aside until the foreign-key pass puts them back. On SQL Server, MySQL and MariaDB also a foreign key [taken off for a column change](#changed-keys-and-constraints). On SQL Server and PostgreSQL also a changed foreign key taken off for the table data (`ForDelivery`; see [Rows a changed foreign key would refuse](#rows-a-changed-foreign-key-would-refuse)). Empty between deployments, except for a key that is still off and, on MySQL and MariaDB, one that is [back over rows without a parent](#changed-keys-and-constraints). On SQL Server and PostgreSQL a deploy holds a shared lock from then until its foreign-key pass ends (SQL Server application lock `SchemaSmith_RebuildSetAside`; PostgreSQL advisory lock `hashtext('SchemaSmith:RebuildSetAside'), 0`), and another deploy leaves its rows to it while it does. The lock ends with the session, so a stopped deploy's rows are put back by the next one. |
| `PendingIndexSwaps` | The changed indexes and constraints the table step leaves in force for the indexes step to [replace](#changed-keys-and-constraints): primary keys, unique constraints and unique indexes, exclude constraints on PostgreSQL, and on MySQL and MariaDB every changed index except a full-text one. Kept in a table so that a deploy resumed with `--ResumeQuench` between the two steps still replaces them. Empty once a deployment succeeds; a replacement the stored rows refused leaves its row, which the next deployment decides again. |
| `SetAsideSecurityPolicies` (SQL Server only) | The [schema-bound security policies](#schema-bound-dependents) a deploy has off for its column changes when the template has a memory-optimized table, each with the statement that creates it. Empty between deployments; a deploy that was killed leaves its rows, and the next one creates those policies again. A deploy holds a shared application lock, `SchemaSmith_SecurityPolicyOff`, while its policies are off, and another deploy leaves the rows to it. |
| `StatusMessages` (MySQL and MariaDB only) | The progress lines the procedures write as they go, since a procedure on these engines cannot print to the client. SchemaQuench reads them during a step and deletes its session's rows afterwards; anything older than an hour is cleared whenever kindling re-installs the routines. |

On MySQL and MariaDB the names are `SchemaSmith_KindleStamp`, `SchemaSmith_CompletedMigrationScripts`, and so on; the quench steps also create session temporary tables with a `_SchemaSmith_` prefix, which exist only for the connection and are dropped as each work unit ends.

**The routines.** The quench procedures listed under [Modular Quench Procedures](#modular-quench-procedures), the functions they share, the procedures that generate table and view JSON for SchemaTongs, and the gate functions that tell the table pass what the detected version supports. Kindling runs about ninety scripts on SQL Server, eighty on PostgreSQL and a hundred and twenty-five on MySQL and MariaDB; apart from the ones that create the schema and the tables, each creates between one and seven routines. On SQL Server, a database below compatibility level 130 or a server older than SQL Server 2017 gets the XML-ingest set instead, as does any database when [`Target:CompatEncoding`](engine-compatibility.md#forcing-the-encoding) is `legacy` (`modern` forces the JSON set): `BootstrapTableQuench`, `IndexOnlyQuench` and `IndexedViewQuench` come in XML versions under the same names, `GenerateTableXml` and `GenerateIndexedViewXml` are installed instead of the two JSON generators, and `fn_FormatJson` is left out. MariaDB receives its own versions of twenty MySQL routines (nineteen below 10.2.22, where it keeps MySQL's `SchemaSmith_ColumnLevelCheck`), again under the same names, for the catalog views and syntax the two engines do not share. The PostgreSQL routines run with the caller's rights. On MySQL and MariaDB every routine that changes a database runs with the caller's rights (`SQL SECURITY INVOKER`); the routines that only read the catalog run with the rights of the account that kindled them, and answer only for the database they are installed in, apart from two a deploy uses to wait for a table (`SchemaSmith_WaitForTable` and `SchemaSmith_BaseTableExists`): given another database and a table name, they say only whether a table or view of that name exists there, nothing of what it holds, and wait while another session's DDL holds it. In a [drift helper database](#how-it-reads-the-targets) every routine runs with the caller's rights.

**When kindling runs.** On every work unit, as step 4 of the [database quench sequence](#database-quench-sequence), after the target's version is detected and the folder gates have run, under a lock per database (`sp_getapplock`, `pg_advisory_lock` or `GET_LOCK`) so parallel work units on one database install once. The stamp is a hash of the scripts exactly as they would be installed, with the session `sql_mode` folded in on MySQL and MariaDB, and it is compared with the `KindleStamp` row. A match returns after one read; anything else re-installs every routine and rewrites the stamp. So whatever changes the installed text re-kindles: a SchemaSmith release whose helper scripts changed, a different `sql_mode`, and [`ForceReKindle`](#forcerekindle), which skips the comparison. On SQL Server the text also depends on the ingest encoding, the detected major version, whether the server reports XML compression and the unsupported-feature policy, so a change to any of them re-kindles there; on MariaDB it depends on whether the server has `INFORMATION_SCHEMA.CHECK_CONSTRAINTS`. PostgreSQL, MySQL and MariaDB read the server version and the policy at run time instead: a changed policy never re-kindles there, and a server upgrade does so only through a changed `sql_mode` or, on MariaDB, that view. `KindleTheForge: false` skips the step entirely, as does the `--SkipKindlingForge` switch, or the bare word `SkipKindlingForge` anywhere on the command line; a `--WhatIf` run kindles like a real one.

**Removing it.** SchemaSmith's objects are ordinary objects, and dropping them takes nothing of yours with them. Your tables, indexes, scripts and data are untouched; what you lose is the memory of what was applied, so the next deploy re-kindles, runs every migration script again unless you keep the tracking table, and compares expressions by the engine's rendering until it has recorded them again.

> **SQL Server:** the schema cannot be dropped while it holds objects, so generate the drops from the catalog and run them, then drop the schema. The script below takes the recyclebin hooks, if you installed them, along with everything else in the schema.
> ```sql
> DECLARE @sql NVARCHAR(MAX) = N'';
> SELECT @sql += N'DROP ' + CASE WHEN o.[type] = 'U' THEN N'TABLE' WHEN o.[type] = 'P' THEN N'PROCEDURE' ELSE N'FUNCTION' END
>              + N' SchemaSmith.' + QUOTENAME(o.[name]) + N';' + CHAR(10)
>   FROM sys.objects o
>   WHERE o.[schema_id] = SCHEMA_ID(N'SchemaSmith') AND o.[type] IN ('U', 'P', 'FN', 'IF', 'TF')
>   ORDER BY CASE o.[type] WHEN 'P' THEN 1 WHEN 'U' THEN 2 ELSE 3 END;
> EXEC sys.sp_executesql @sql;
> DROP SCHEMA SchemaSmith;
> ```
> What stays behind: the `ProductName` and `PreventDrop` extended properties on your tables, the `ProductName` property on your indexes and the `SchemaSmith_Product` and `SchemaSmith_Template` properties on your indexed views -- the ownership marks. They are harmless, and `sys.sp_dropextendedproperty` removes them object by object.

> **PostgreSQL:** one statement, because every object is in the schema and `CASCADE` follows the dependencies. It also drops the recyclebin hooks and any table they keep in that schema.
> ```sql
> DROP SCHEMA "SchemaSmith" CASCADE;
> ```

> **MySQL and MariaDB:** generate the drops from `INFORMATION_SCHEMA` -- the routines and the tables share the prefix -- and run the statements it returns. `SchemaSmith_CustomTableDrop` and `SchemaSmith_CustomTableRestore` match the pattern too, if you installed them.
> ```sql
> SELECT CONCAT('DROP ', ROUTINE_TYPE, ' `', ROUTINE_NAME, '`;')
>   FROM INFORMATION_SCHEMA.ROUTINES
>   WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME LIKE 'SchemaSmith\_%'
> UNION ALL
> SELECT CONCAT('DROP TABLE `', TABLE_NAME, '`;')
>   FROM INFORMATION_SCHEMA.TABLES
>   WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME LIKE 'SchemaSmith\_%';
> ```

The deploy machine keeps its own traces: the log directories and the [checkpoint files](#checkpoint-and-resume) under the checkpoint directory, which a clean run removes for its own targets.

---

## Overlapping Deploys

Two deploys of the same product to the same database must not run at once: both would run every run-once migration script neither has recorded, and an older release that finishes last would undo a newer one's changes. Before it changes anything, a deploy takes a lock for its product, template and schema in the target database (an application lock on SQL Server, an advisory lock on PostgreSQL, a named lock on MySQL and MariaDB), held by its session until that target is done. A second deploy that finds the lock held does not wait: it fails that target with exit code `2`, `Another deploy of product ... is running against <database>`, naming the other run from the [deployment record](#deployment-record) when it has written its row, and the session that holds the lock with the statement that ends it (`KILL <id>;`, or `SELECT pg_terminate_backend(<pid>);`) where the account can see it, and changes nothing in that database. Product `Before` scripts run per server ahead of every database, on every deploy, so they may already have run; a refused deploy writes no deployment-record row. A process that dies releases the lock with its connection, with one exception on MySQL and MariaDB: a session whose statement is waiting on a lock lives on after its client is gone, holding the deploy lock until that wait ends. A deploy stopped with Ctrl-C ends its own sessions, so its lock goes with it; after one killed outright, the refusal names the leftover session, and ending it frees the target. The server can take a moment to finish ending it, usually well under a second but several on a busy server; a deploy started in that moment is still refused, and the lock clears by itself, so run the deploy again. A deploy whose own session is ended under it (killed, or ended by an administrator) reopens the session and takes the lock back where only its own sessions hold it; on SQL Server that check reads the server's list of locks, which needs `VIEW SERVER STATE`, so for an account without it the target stops there, with the failed script's error first and then that the lock could not be checked. On MySQL and MariaDB the old session can hold the lock for a moment while the server ends it, so the deploy waits up to 2 seconds for a holder that is no longer in the session list the account can see, and stops at once, naming the holder, when it is still connected. `--WhatIf` and `--Drift` take no deploy lock. A second lock, the kindle lock, guards the installing of SchemaSmith's helpers in a database: only a run whose helpers there are missing or from another version takes it (a deploy, a preview or a drift check alike), and a run whose helpers are current never waits for it. A run that has to wait for another run's kindle waits as long as `Target:LockTimeoutSeconds` when that is set, and otherwise 60 seconds on SQL Server, MySQL and MariaDB and without a limit on PostgreSQL; if the wait runs out, the target fails with exit code `2`, naming the session that holds the lock where the account can see it. The lock is a guard rail, not an ordering: serialize deploys per target in the pipeline, as [Two deploys at once](../guide/11-edge-cases.md#two-deploys-at-once) explains.

## Deployment Record

Every deployment leaves a row in the target's `SchemaSmith.DeploymentHistory` table (`SchemaSmith_DeploymentHistory` on MySQL and MariaDB): one row per template deployed to a database, or per schema for a schema template. It answers, with a query on the database itself, when it was last deployed, from which release, by whom and how that ended, when the deployment summary from that day is somewhere else.

A row is written as `Started` before the first change, on its own connection, so a run that dies a moment later still leaves it. When the target finishes it becomes `Success`, `Failed`, or `Incomplete` (a feature the target could not take was downgraded), with the finish time and how many changes the run applied. `--WhatIf`, `--Drift`, `--Validate`, `--TestConnection` and `--PreviewTargets` write nothing. SchemaQuench never reads the table to decide anything, and writing it never fails a deployment: a write that does not go through is one warning. On a data fix (`KindleTheForge` and `UpdateTables` both off) it is one Info line instead, so `--ExitNonZeroOnWarning` does not fail the fix: a data fix runs on the helpers and grants the last full release left, and the table is missing on a database an earlier release kindled until a deploy with kindling on creates it. The account writing it needs `SELECT`, `INSERT`, `UPDATE` and `DELETE` on the table (the `DELETE` removes rows past the retention below); the [data fix grants](datafix-role-grants.md) include them. A removal that does not go through keeps this deployment's row and says so.

| Column | Holds |
|---|---|
| `RunId` | The deployment summary's `run.id`: the key that joins this row to a `Summary.json` |
| `Product`, `Template`, `SchemaName` | What was deployed where; `SchemaName` only for a schema template |
| `StartedUtc`, `FinishedUtc` | UTC, from the machine that ran SchemaQuench; `FinishedUtc` is null until the target finishes |
| `Outcome`, `ChangesApplied` | `Started`, `Success`, `Failed` or `Incomplete`; the changes this run made to this target (`0`: it found nothing to do) |
| `ToolVersion`, `PackageHash` | The SchemaQuench version and the package's content hash (`run.package.contentHash`) |
| `SourceCommit`, `SourceBranch`, `RunLabel`, `PipelineUrl` | The [run identity](deployment-summary-report.md#run-identity) |
| `Actor`, `DeployedAs` | Who ran it (the CI actor, or the operating-system user) and the login the database saw, asked of the engine. Names, never credentials |
| `ResumedFromRunId` | On a `--ResumeQuench` run, the run whose checkpoint it took up; that run's own row stays `Started` |
| `EngineVersion`, `EngineEdition`, `CompatibilityLevel` | From the summary's [`targets[].engine`](deployment-summary-report.md#targetsengine): its `version`; its `edition`, or where the engine names none (MariaDB, a MySQL cloud build) its `editionText` cut to 64 characters, `NULL` on PostgreSQL; and on SQL Server the database's `compatibilityLevel` |

| Setting | Default | Effect |
|---|---|---|
| `DeploymentHistory` | `on` | `off` (or `false`) writes nothing. The table is there either way, as an empty helper table. `on` and `true` write the row; any other value logs a warning and the row is written. |
| `DeploymentHistoryRetentionDays` | `400` | After each deployment, this product's rows that started longer ago than this are removed. `0` keeps everything. A value that is not a whole number, 0 or more, logs a warning and `400` is used. |

The last five deployments, the last 30 days, and runs that started and never finished (a `Started` row may also be a run still going):

```sql
-- SQL Server
SELECT TOP (5) StartedUtc, FinishedUtc, Outcome, Template, SchemaName, ToolVersion, RunLabel, SourceCommit, DeployedAs
  FROM SchemaSmith.DeploymentHistory ORDER BY StartedUtc DESC;
SELECT * FROM SchemaSmith.DeploymentHistory WHERE StartedUtc >= DATEADD(DAY, -30, SYSUTCDATETIME()) ORDER BY StartedUtc DESC;
SELECT RunId, StartedUtc, Template, SchemaName FROM SchemaSmith.DeploymentHistory WHERE Outcome = 'Started' ORDER BY StartedUtc DESC;
```

```sql
-- PostgreSQL
SELECT "StartedUtc", "FinishedUtc", "Outcome", "Template", "SchemaName", "ToolVersion", "RunLabel", "SourceCommit", "DeployedAs"
  FROM "SchemaSmith"."DeploymentHistory" ORDER BY "StartedUtc" DESC LIMIT 5;
SELECT * FROM "SchemaSmith"."DeploymentHistory" WHERE "StartedUtc" >= (now() AT TIME ZONE 'utc') - interval '30 days' ORDER BY "StartedUtc" DESC;
SELECT "RunId", "StartedUtc", "Template", "SchemaName" FROM "SchemaSmith"."DeploymentHistory" WHERE "Outcome" = 'Started' ORDER BY "StartedUtc" DESC;
```

```sql
-- MySQL and MariaDB
SELECT StartedUtc, FinishedUtc, Outcome, Template, ToolVersion, RunLabel, SourceCommit, DeployedAs
  FROM SchemaSmith_DeploymentHistory ORDER BY StartedUtc DESC LIMIT 5;
SELECT * FROM SchemaSmith_DeploymentHistory WHERE StartedUtc >= UTC_TIMESTAMP() - INTERVAL 30 DAY ORDER BY StartedUtc DESC;
SELECT RunId, StartedUtc, Template FROM SchemaSmith_DeploymentHistory WHERE Outcome = 'Started' ORDER BY StartedUtc DESC;
```

## Permissions

SchemaQuench runs as whatever login the connection string names, and it asks that login to do three different kinds of work: install and read its own helpers, change your tables, and run your scripts. The right grant set follows from which of those a deploy actually does -- a full release needs all three, a [data fix](#partial-package-deployments-data-fixes) needs almost none of the first two -- so this section says what the run executes on each engine and leaves the mapping to your engine's grants to you, where the engine's own documentation is the authority.

**What every run does.**

- **Connects and reads.** The pre-flight opens a connection to each configured server's admin database (`master`, `postgres`, `information_schema`) and runs `SELECT @@SERVERNAME`, `SELECT inet_server_addr()` or `SELECT @@hostname`; the product's `ValidationScript`, `BaselineValidationScript` and each template's `DatabaseIdentificationScript` run there too (an identification script runs in the template's `IdentificationDatabase` instead, when it names one), and need whatever they read. Each work unit then reads the server version and, on SQL Server, the database's compatibility level from `sys.databases`.
- **Kindles.** Unless `KindleTheForge` is `false`, step 4 of the [database quench sequence](#database-quench-sequence) creates or replaces everything listed under [What SchemaSmith Installs](#what-schemasmith-installs-in-your-database): the schema on SQL Server and PostgreSQL, the procedures and functions, the tables (through `BootstrapTableQuench`), and the kindle lock (`sp_getapplock`, `pg_advisory_lock`, `GET_LOCK`). The table steps create session temporary tables on every engine.
- **Uses its own tables.** `KindleStamp` is read on every run; `CompletedMigrationScripts` is read before each tracked slot and written after each script (see [When the record cannot be read or written](#when-the-record-cannot-be-read-or-written)); `ScriptStamp` is read before and written after each object script; `ExpressionMap` is written at the start of the table work, for an existing expression a scratch copy of its table proves unchanged, and again at the end, for what the run applied -- a failure at the end is logged, not fatal; at the start, on MySQL and MariaDB, a login that may not write it records nothing and the run applies those expressions as before, while any other failure there fails the step; `ChangeAudit` is written by the procedures and read and cleared by SchemaQuench; `StatusMessages` likewise on MySQL and MariaDB.
- **Changes your tables.** With `UpdateTables` on, the procedures create, alter, rename and drop tables, columns, indexes, constraints and statistics in every schema the package declares, and write descriptions and ownership marks on them. What else they execute depends on the engine, below.
- **Runs your scripts.** Object, migration, setup and product scripts run as written, under the deploy login. A script that creates a trigger, event, procedure or function needs the engine's right to do so.

> **SQL Server:** kindling runs `CREATE SCHEMA SchemaSmith` once, then `CREATE PROCEDURE`, `CREATE FUNCTION` and `CREATE TABLE` in it. The table steps run `CREATE`, `ALTER` and `DROP` on tables, indexes, constraints and statistics in the product's schemas, `sp_rename` for an `OldName`, and `sp_addextendedproperty`, `sp_updateextendedproperty` and `sp_dropextendedproperty` for the ownership marks (`ProductName` and `PreventDrop` on your tables, `ProductName` on your indexes, `SchemaSmith_Product` and `SchemaSmith_Template` on your indexed views) and for the `MS_Description` and other extended properties your package declares on tables, columns, constraints and indexes, and the descriptions of indexed views and their indexes. Declared features add their own statements: `sys.sp_cdc_enable_table` and `sys.sp_cdc_disable_table` for Change Data Capture, which SQL Server restricts to members of `db_owner`; `ALTER TABLE … ENABLE / DISABLE CHANGE_TRACKING`; `ALTER TABLE … SET (FILESTREAM_ON = …)` and FILESTREAM columns; `ALTER TABLE … SET (SYSTEM_VERSIONING = …)` for temporal tables; ledger tables created `WITH (LEDGER = ON)`. A table rebuild under [`RebuildPolicy`](configuration.md#rebuildpolicy) creates, fills, renames and drops a copy of the table. Enabling CDC or Change Tracking on the *database* is never done by SchemaSmith; a [`Setup` script](#the-setup-slot) of yours does that.

> **PostgreSQL:** kindling runs `CREATE SCHEMA IF NOT EXISTS "SchemaSmith"`, which needs `CREATE` on the database the first time, then `CREATE OR REPLACE PROCEDURE`, `CREATE OR REPLACE FUNCTION` and `CREATE TABLE` in that schema, which the role that created the schema owns; each time it installs, it also runs `DROP PROCEDURE IF EXISTS` and `DROP FUNCTION IF EXISTS` for the signatures some routines had in earlier releases. Every helper runs with the caller's rights -- none is `SECURITY DEFINER` -- and PostgreSQL lets only a table's owner, or a member of the owning role, run `ALTER TABLE`, `CREATE INDEX` on it, `COMMENT ON` it or set its `REPLICA IDENTITY`, so the deploy role must own the product's tables or be a member of the role that does. The table steps also use `CREATE TEMPORARY TABLE` (the database's `TEMPORARY` privilege), and a column type change that takes a published table out of its publication and back runs `ALTER PUBLICATION`, which only the publication's owner may do.

> **MySQL and MariaDB:** kindling runs `DROP` and `CREATE PROCEDURE` and `FUNCTION` in the target database, `CREATE TABLE` for the `SchemaSmith_*` tables and `CREATE TEMPORARY TABLE` for the working set, so the account needs the right to create routines, tables and temporary tables there. With binary logging on, the server's own rule for who may create a stored function applies (`log_bin_trust_function_creators`, or the privilege your version substitutes for it). Every routine says whose rights it runs with: the ones that change a database run with the caller's (`SQL SECURITY INVOKER`), and the others, which read the catalog or compute a value, with the kindling account's (`SQL SECURITY DEFINER`), so they keep reading with its rights after a lower-privilege account takes over the deploys. So an account that holds `EXECUTE` on the whole database can read through them how any table in it is defined, one it has no rights on included; to keep that from an account, grant it `EXECUTE` on the routines it needs, not on `db.*`. The table steps run `CREATE`, `ALTER`, `DROP` and `RENAME TABLE`, `CREATE INDEX` and `ALTER TABLE … ADD CONSTRAINT … FOREIGN KEY` in the database; a declared event runs `CREATE EVENT` and `DROP EVENT`; and the permission carry-across reads `mysql.procs_priv`, with the kindling account's rights, to see a routine's grants before a script drops it -- when that account cannot read it the run says so and the deploy continues without them.

### Installing the helpers

SchemaQuench and SchemaTongs install SchemaSmith's helpers ([What SchemaSmith Installs](#what-schemasmith-installs-in-your-database)) in a database the first time they work there, and replace them when a run of another SchemaSmith version, or with other settings, arrives. On a database already set up by a run of this version the helpers are only read, so an account needs no more for SchemaSmith itself than `SELECT` on SchemaSmith's tables and `EXECUTE` on its routines, besides its rights on your objects; a read-only copy (a replica, a read-only database) works the same way. Only a run whose helpers are missing or from another version installs them, and that needs the rights below, measured on each engine by leaving each right out in turn. An account without them is told what SchemaSmith was doing, the engine's own words and the grant for its engine, and the run stops before it changes anything, with exit code `3`.

> **SQL Server:** Grant this account CREATE PROCEDURE, CREATE FUNCTION and CREATE TABLE in the database, with CREATE SCHEMA (or ALTER ANY SCHEMA) where the helpers are not there yet; to replace helpers another account installed, also ALTER ANY SCHEMA, EXECUTE, SELECT, INSERT, UPDATE and DELETE. The account that creates the `SchemaSmith` schema owns it.

> **PostgreSQL:** Grant this account CREATE on the database where the helpers are not there yet; helpers another role installed can be replaced only by that role or a member of it. PostgreSQL lets only a routine's owner, or a member of the owning role, replace it, so no database grant lets another role update helpers that a superuser installed: run the update as that role, or install with the role that will keep running SchemaSmith.

> **MySQL:** Grant this account CREATE, ALTER, CREATE ROUTINE, ALTER ROUTINE, INSERT, DELETE and CREATE TEMPORARY TABLES on the database and PROCESS on the server (with binary logging on, also SUPER or log_bin_trust_function_creators=1; and, from MySQL 8.0, SYSTEM_USER when the helpers there were installed by an account that holds it, such as root). The helpers that read the catalog or compute a value run with the rights of the account that installed them (`SQL SECURITY DEFINER`), so that account needs `PROCESS`, and an account that only calls them later does not; the ones that change a database run with the deploying account's own rights (see [Least rights for previews](#least-rights-for-previews)). `SYSTEM_USER` is the server's own rule for replacing a routine whose definer holds it; install with the account that will keep running SchemaSmith, or grant `SYSTEM_USER` for the update.

> **MariaDB:** Grant this account CREATE, ALTER, CREATE ROUTINE, ALTER ROUTINE, INSERT, DELETE and CREATE TEMPORARY TABLES on the database (with binary logging on, also SUPER or log_bin_trust_function_creators=1).

> **Tables another session is changing (MariaDB, MySQL 5.7).** A table that another session's DDL holds, and that the package neither declares nor owns, is read around rather than waited for. Whether it has a foreign key into a declared table is read from InnoDB's own catalog, which needs `PROCESS` on the installing account. Without it, a change that such a key would depend on waits for that table, and stops past the lock wait, naming the table: a primary key or index-spelling change on MariaDB, and a table rebuild on both. Granting `PROCESS` lets the deploy decide without waiting. A `--WhatIf` preview that could not read those keys says so and is not a clean result (exit code `1`).

**Every declared table.** A deploy, a `--WhatIf` preview and a `--Drift` check compare each table the package declares with the one on the target, so the account must see every one of them in full. On SQL Server any right on a table shows it and all its columns; a table hidden from the account (no right on it, or `DENY VIEW DEFINITION`) stops the target before anything is compared, naming the table and `VIEW DEFINITION`. On PostgreSQL the account needs a privilege on the whole table (`SELECT` is enough) and `USAGE` on its schema: a privilege on only some columns shows only those, and the target stops naming the table. A drift check reports such a target as one that could not be checked, exit code `2`. On MySQL and MariaDB the comparison reads the catalog with the caller's own rights, which list a table only to an account holding a privilege on it, and only the columns it holds one on: a right on the table or the database shows every column, a right on some columns shows only those. A helper that runs with the installer's rights counts each declared table's columns, and a table the account sees fewer of stops the target, naming it. On SQL Server and PostgreSQL, a declared table the account cannot fully see stops that target's deploy, `--WhatIf` preview and `--Drift` check alike, and the message names the table; a table whose `ShouldApplyExpression` is false on that target is not checked.

**CreateIfMissing** provisions databases and schemas and needs the rights that implies; see [CreateIfMissing](#createifmissing).

**WhatIf needs the same.** A `--WhatIf` run kindles, reads and writes SchemaSmith's own tables and runs every procedure in preview mode, which writes `ChangeAudit` and, on MySQL and MariaDB, `StatusMessages`. Only your objects are left unchanged; under a reader account a preview fails at kindling whenever the helpers need installing or refreshing.

**The reduced profile.** A deploy with `KindleTheForge`, `UpdateTables`, `DropTablesRemovedFromProduct` and `TrackRunOnceMigrations` off runs only your scripts and the reads above; the [Datafix Role Grants](datafix-role-grants.md) reference gives a per-engine grant set for it. With `TrackRunOnceMigrations` on, add `SELECT`, `INSERT` and `DELETE` on `CompletedMigrationScripts` (and `USAGE` on the schema on PostgreSQL); a deploy that also runs object scripts writes `ScriptStamp`, and an account that cannot is told once and continues.

### SchemaSmith's own tables are control tables

A deploy acts on what SchemaSmith's own tables record, with the rights of the account that runs it. An account that can write those tables can make the next deploy do what the package does not declare, so write access to them belongs to the accounts that deploy and to nobody else. A datafix account needs only the SchemaSmith tables its runs use, as the [Datafix Role Grants](datafix-role-grants.md) reference lists them.

| Table | What a row another account writes makes the next deploy do | Engines |
|---|---|---|
| `SchemaSmith_ProductOwnership` (`SchemaSmith.ProductOwnership` on PostgreSQL) | With [`DropTablesRemovedFromProduct`](configuration.md#droptablesremovedfromproduct) on, a row naming a table the package does not declare makes the deploy drop that table, after the foreign keys that point at it. An account holding only `INSERT`, `UPDATE` and `DELETE` on the database gets a table dropped that it could only empty. | MySQL, MariaDB, PostgreSQL. SQL Server drops a table only when the table itself also carries the product's `ProductName` extended property, which takes rights to change the table, so a row alone drops nothing there. |

The table lists the one effect measured. SchemaSmith's other tables also decide what a deploy runs or skips; they are not listed because their effects have not been measured, not because a row written there is harmless.

**The grants that include these tables without naming them.** On MySQL and MariaDB, `INSERT`, `UPDATE` or `DELETE` granted on the database (`ON db.*`), on a database pattern that matches it (`` ON `d%`.* ``) or on every database (`ON *.*`); on PostgreSQL, the same rights granted `ON ALL TABLES IN SCHEMA "SchemaSmith"`, or held through a role; on SQL Server, `db_datawriter`, `db_owner`, and `INSERT`, `UPDATE` or `DELETE` granted on the database or on the `SchemaSmith` schema. An application account given one of these for its own tables can write SchemaSmith's too: grant it its tables one by one instead.

**Who can write them.** Run the query for your engine in the target database, as an administrator. Each lists the accounts, roles or users that hold a right to insert, update or delete rows in SchemaSmith's tables (on PostgreSQL, or to truncate them), and how they hold it, within the limits it names.

> **MySQL and MariaDB** (needs `SELECT` on the `mysql` schema; run with the target database selected). Grants on the database, on a pattern that matches it, on every database (`every database`), on a table, and on a column are listed. A role appears under its own name; list the accounts granted it with `SELECT * FROM mysql.role_edges` on MySQL or `SELECT * FROM mysql.roles_mapping` on MariaDB. On MySQL with `partial_revokes` on, an account granted a right on every database and refused it on this one still appears as `every database`: `SHOW GRANTS FOR` the account shows the revoke.
>
> ```sql
> SELECT CONCAT(User, '@', Host) AS account, 'every database' AS reach
>   FROM mysql.user WHERE 'Y' IN (Insert_priv, Update_priv, Delete_priv)
> UNION ALL
> SELECT CONCAT(User, '@', Host), CONCAT('database ', Db)
>   FROM mysql.db WHERE DATABASE() LIKE Db AND 'Y' IN (Insert_priv, Update_priv, Delete_priv)
> UNION ALL
> SELECT CONCAT(User, '@', Host), CONCAT('table ', Table_name)
>   FROM mysql.tables_priv
>  WHERE Db = DATABASE() AND LOWER(Table_name) LIKE 'schemasmith\_%'
>    AND (FIND_IN_SET('Insert', Table_priv) OR FIND_IN_SET('Update', Table_priv) OR FIND_IN_SET('Delete', Table_priv))
> UNION ALL
> SELECT CONCAT(User, '@', Host), CONCAT('column ', Table_name, '.', Column_name)
>   FROM mysql.columns_priv
>  WHERE Db = DATABASE() AND LOWER(Table_name) LIKE 'schemasmith\_%'
>    AND (FIND_IN_SET('Insert', Column_priv) OR FIND_IN_SET('Update', Column_priv))
> ORDER BY 1, 2;
> ```

> **PostgreSQL** (run connected to the target database). Lists each login role with the rights it can use on each table, held directly, on some columns, or through a role it inherits or may `SET ROLE` to, and superusers. A role without `USAGE` on the `SchemaSmith` schema cannot reach the tables and is not listed.
>
> ```sql
> SELECT r.rolname AS role, c.relname AS "table", string_agg(DISTINCT p.priv, ', ') AS rights
>   FROM pg_class c
>   JOIN pg_namespace n ON n.oid = c.relnamespace
>  CROSS JOIN pg_roles r
>  CROSS JOIN unnest(ARRAY['INSERT', 'UPDATE', 'DELETE', 'TRUNCATE']) AS p(priv)
>  WHERE n.nspname = 'SchemaSmith' AND c.relkind IN ('r', 'p') AND r.rolcanlogin
>    AND EXISTS (
>        SELECT 1 FROM pg_roles w
>         WHERE (w.oid = r.oid OR pg_has_role(r.oid, w.oid, 'USAGE')
>                OR pg_has_role(r.oid, w.oid, CASE WHEN current_setting('server_version_num')::int >= 160000 THEN 'SET' ELSE 'MEMBER' END))
>           AND has_schema_privilege(w.oid, n.oid, 'USAGE')
>           AND (has_table_privilege(w.oid, c.oid, p.priv)
>                OR (p.priv IN ('INSERT', 'UPDATE') AND has_any_column_privilege(w.oid, c.oid, p.priv))))
>  GROUP BY r.rolname, c.relname
>  ORDER BY 1, 2;
> ```

> **SQL Server** (run in the target database). Lists members of `db_owner` and `db_datawriter`, grants on the database, the `SchemaSmith` schema or its tables, the owners of the schema and its tables, and the members of any role listed, through nested roles. A `DENY` is not taken into account, so a user denied the right can still appear; logins in the `sysadmin` server role can write every table and act as `dbo`.
>
> ```sql
> WITH writers (principal_id, reach) AS (
>     SELECT m.member_principal_id, CAST('member of ' + r.name AS nvarchar(400)) COLLATE DATABASE_DEFAULT
>       FROM sys.database_role_members m
>       JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
>      WHERE r.name IN ('db_owner', 'db_datawriter')
>     UNION ALL
>     SELECT d.grantee_principal_id, CAST(d.permission_name + ' on ' + CASE d.class WHEN 0 THEN 'the database'
>              WHEN 3 THEN 'schema ' + SCHEMA_NAME(d.major_id)
>              ELSE OBJECT_SCHEMA_NAME(d.major_id) + '.' + OBJECT_NAME(d.major_id) END AS nvarchar(400)) COLLATE DATABASE_DEFAULT
>       FROM sys.database_permissions d
>      WHERE d.state IN ('G', 'W') AND d.permission_name IN ('INSERT', 'UPDATE', 'DELETE', 'CONTROL')
>        AND (d.class = 0 OR (d.class = 3 AND d.major_id = SCHEMA_ID('SchemaSmith'))
>             OR (d.class = 1 AND OBJECT_SCHEMA_NAME(d.major_id) = 'SchemaSmith'))
>     UNION ALL
>     SELECT s.principal_id, CAST('owner of schema SchemaSmith' AS nvarchar(400)) COLLATE DATABASE_DEFAULT
>       FROM sys.schemas s WHERE s.name = 'SchemaSmith'
>     UNION ALL
>     SELECT o.principal_id, CAST('owner of SchemaSmith.' + o.name AS nvarchar(400)) COLLATE DATABASE_DEFAULT
>       FROM sys.objects o WHERE o.schema_id = SCHEMA_ID('SchemaSmith') AND o.principal_id IS NOT NULL
>     UNION ALL
>     SELECT m.member_principal_id, CAST('member of ' + USER_NAME(w.principal_id) + ', which has ' + w.reach AS nvarchar(400)) COLLATE DATABASE_DEFAULT
>       FROM writers w
>       JOIN sys.database_role_members m ON m.role_principal_id = w.principal_id
> )
> SELECT DISTINCT USER_NAME(principal_id) AS principal, reach FROM writers ORDER BY 1, 2;
> ```

**Preview before a deploy that drops.** With `DropTablesRemovedFromProduct` on, a [`--WhatIf`](#whatif-mode) run lists each table the deploy would drop, on MySQL and MariaDB as ``DROP TABLE `d`.`victim` `` and on PostgreSQL as `Dropping table public.victim (no longer in product)`. A table there that you did not remove from the package is a reason to read `SchemaSmith_ProductOwnership` before deploying.

---

## Expression change detection

Every engine rewrites an expression when it stores it. SQL Server turns `RetentionDays <= 365` into
`([RetentionDays]<=(365))`; PostgreSQL turns `starts_with(tag, 'a')` into `starts_with(tag, 'a'::text)`; MySQL
turns a generated column's `concat(Tag, 'x')` into `concat(Tag,'x')`. Comparing what you wrote against what the catalog
reports therefore never matches for anything non-trivial -- so a check constraint, computed column or generated
column could be re-applied on **every** deploy, at exit 0, with nothing in the log to say why.

SchemaSmith answers the question from what it applied instead of from the text. A table it owns,
`SchemaSmith.ExpressionMap` (`SchemaSmith_ExpressionMap` on MySQL and MariaDB), records for each expression: the
text your package declared, the text the engine reported back immediately afterwards, and the engine version
(and on SQL Server the compatibility level) in force at the time. On the next deploy:

| What moved | What SchemaSmith does |
|---|---|
| Nothing | Leaves the object alone, however differently the two texts read. |
| Your declaration | Applies it. |
| The live object (someone edited it by hand) | Re-applies your declaration. Drift is still corrected -- this is not a one-sided comparison that trusts the package and stops looking at the server. |
| The engine version or compatibility level | **Re-baselines**: re-reads the live text and updates its record, without touching the object. |

That last row matters on SQL Server, where an expression's stored text is frozen at the compatibility level it
was created under -- so a database migrated from 100 to 160 holds both forms indefinitely. Re-applying every
expression-bearing object on the first deploy after a compatibility bump would be a far larger event than the
churn this removes, so SchemaSmith re-baselines and leaves your objects alone.

**An expression SchemaSmith has not applied is checked by the engine itself.** A database built by hand or by
another tool, or a declaration you reworded, has no record yet. Rather than re-apply every such expression whose
text differs, SchemaQuench applies your declared text to an empty copy of the table, reads back what the engine
stored, and compares that with the live object byte for byte. Identical means the live object *is* your
declaration: it is recorded and left alone, and the log says how many were verified this way. Anything else --
a different rendering, or an expression the copy could not take -- is applied, as it would have been. The copy
lives in the same database (so it renders at that database's compatibility level and can call its functions) and
is rolled back on SQL Server and PostgreSQL, which is why the check runs under `WhatIf` too. On MySQL and MariaDB
the copy is a real table for a moment, so `WhatIf` skips the check and previews such an expression as a change.
Nothing needs migrating, and the table can be emptied at any time: the worst case is one more check.

**A re-baseline is logged, not silent.** The deploy log says how many records were refreshed and for which
version -- `Re-baselined 3 recorded expression(s) ... No object was changed.` -- so an engine upgrade is visible in
the first deploy after it. On PostgreSQL a major upgrade can change how the engine renders an expression it already
stores; such a record is checked on a copy like any unrecorded expression and logged as `Re-baselined ... recorded
under an earlier PostgreSQL major version`, again without touching the object.

**Covered surfaces:** check constraints, computed columns, column defaults, and filtered-index and
filtered-statistic predicates (SQL Server); check constraints, generated columns, column and domain defaults, index key
expressions, partial-index predicates (on tables and materialized views), exclusion-constraint keys and predicates,
extended-statistics expressions, row-level security `USING` / `WITH CHECK` expressions and materialized view
bodies (PostgreSQL); check constraints, generated columns and expression defaults (MySQL, MariaDB). Index keys and predicates and statistic
predicates are covered by `IndexOnlyTableQuenches` too, which compares indexes separately from the full table quench.
The engine check on a copy covers the same surfaces except PostgreSQL's extended statistics, policies and
materialized view bodies, which are re-applied once and then recorded, as before.

Some surfaces never had this problem and are unchanged: SQL Server indexed view bodies and literal column
defaults already compared equal after the engine's own rewrite.

---

## Modular Quench Procedures

The table quench is broken into modular stored procedures, each handling a specific aspect of the table schema. The procedures are deployed during the KindleTheForge step and called in sequence during the database quench. Every platform ships its own implementation; the core procedures are the same everywhere, and each engine adds the procedures its own features need.

**On every engine:**

| Procedure | Responsibility |
|---|---|
| **TableQuench** | The wrapper that runs the whole table sequence below in one call -- what a migration script calls to bootstrap a table. SchemaQuench itself calls the pieces, so it can run scripts between them. |
| **BootstrapTableQuench** | A minimal create-or-rename-or-add-columns procedure with no dependency on the other helpers; it installs SchemaSmith's own tables during kindling. |
| **MissingTableAndColumnQuench** | Renames tables and columns declared with `OldName`, creates tables that exist in the schema package but not in the database, and adds missing columns. |
| **ModifiedTableQuench** | Drops tables removed from the product, elects rebuilds, drops modified or removed indexes, foreign keys, check constraints and statistics, alters existing columns (type, nullability, default, computed/generated), drops removed columns and converges table attributes. See [Column Changes](#column-changes). |
| **MissingIndexesAndConstraintsQuench** | Adds computed and generated columns, and creates the indexes, check constraints, defaults, full-text indexes and (SQL Server, PostgreSQL) statistics the package declares and the database lacks. |
| **ForeignKeyQuench** | Creates, modifies and drops foreign keys to match the schema package. Runs late in the sequence so all referenced tables, columns and data exist. |
| **IndexOnlyQuench** | Alternative to the full sequence. Manages indexes (and, on SQL Server and PostgreSQL, statistics) only -- doesn't create tables, add columns, or manage foreign keys. Used when `IndexOnlyTableQuenches` is enabled on a template. |

**SQL Server:**

| Procedure | Responsibility |
|---|---|
| **PeriodColumnQuench** | Adds the period columns and `PERIOD FOR SYSTEM_TIME` to a table declared `IsTemporal` that has none yet, before any index can name them. |
| **LedgerQuench** | Converges an existing ledger table's generated-column names and `HIDDEN` flags and its ledger view's name (SQL Server 2022 and later), and reports what the engine cannot change. |
| **IndexStateQuench** | Converges each declared index's `Disabled` state once the index exists: disables a declared-disabled index, rebuilds one someone disabled by hand. |
| **FileStreamColumnQuench** | Binds a table to its FILESTREAM filegroup and adds FILESTREAM columns, after the `ROWGUIDCOL` constraint they require exists. |
| **CdcQuench** | Enables and disables Change Data Capture per table and performs the capture-instance rotation `ModifiedTableQuench` decided on. |
| **ChangeTrackingQuench** | Enables and disables Change Tracking per table, after the primary key it requires exists. |
| **EdgeConstraintQuench** | Edge constraints on graph edge tables (SQL Server 2019 and later): created, dropped and re-created on change, dropped by absence under `DropForeignKeysRemovedFromProduct`. |
| **ConstraintStateQuench** | The `Enforced` and `Validated` state of declared foreign keys and check constraints, once they exist. |
| **ExtendedPropertyQuench** | The declared extended properties and descriptions of tables, columns, indexes, foreign keys and check constraints, once they exist. |
| **IndexedViewQuench** | Deploys indexed views with diff-based change detection. |
| **SequenceQuench** | Declared sequences on SQL Server 2012 and later: created, and each attribute `ALTER SEQUENCE` can change converged in place; a changed data type is refused, `Start` applies at creation, and the current value is never touched. |

**PostgreSQL:**

| Procedure | Responsibility |
|---|---|
| **EnumTypeQuench**, **DomainTypeQuench**, **SequenceQuench** | Declared enum types (value-list edits included), domain types and sequences, deployed before the tables that use them. |
| **DescriptionQuench** | The declared `Description` of every table, column and index, as `COMMENT ON`, once the objects exist; `''` removes a comment and an omitted value leaves it alone. |
| **ReplicaIdentityQuench** | `REPLICA IDENTITY`, after the index pass because the `USING INDEX` form names an index. |
| **StatisticsTargetQuench** | The target of each declared extended-statistics object (PostgreSQL 13 and later). |
| **ConstraintStateQuench** | `NOT ENFORCED` / enforced (PostgreSQL 18) and `NOT VALID` / validated state of declared foreign keys and check constraints. |
| **MaterializedViewQuench**, **MissingMaterializedViewIndexesQuench** | Materialized views and their indexes. |

**MySQL and MariaDB:**

| Procedure | Responsibility |
|---|---|
| **EventQuench** | Declared scheduled events: created, dropped and re-created on change, dropped by absence under `DropEventsRemovedFromProduct`. |
| **SequenceQuench** | Declared sequences on MariaDB 10.3 and later, every attribute converged in place and the current value never touched. The MySQL copy of this procedure refuses by name, since MySQL has no sequences. |

The implementation lives in the deployed SQL on the target database -- which means a DBA can read it on the server with `sp_helptext` (SQL Server), `\sf` (PostgreSQL), or `SHOW CREATE PROCEDURE` (MySQL and MariaDB). No black boxes.

### Calling Procedures Directly from Migration Scripts

The quench procedures are deployed to the target database during the KindleTheForge step and remain there afterward. You can call them directly from Before Scripts, After Scripts, or any migration script to bootstrap specific tables or views as part of a data migration.

The typical pattern uses specific-object tokens to quench individual objects that your migration script depends on, rather than passing the entire schema. First, define a token in your `Product.json` or `Template.json`:

```json
{
  "ScriptTokens": {
    "AuditLogTable": "<*SpecificTable*>dbo.AuditLog"
  }
}
```

Then call the procedure from your migration script using the token:

**TableQuench** -- ensures a specific table exists with the right structure before your migration script runs:

> **SQL Server:**
> ```sql
> -- Bootstrap the AuditLog table so we can insert into it during this migration
> EXEC SchemaSmith.TableQuench
>     @ProductName = '{{ProductName}}',
>     @TableDefinitions = '[{{AuditLogTable}}]',
>     @WhatIf = 0,
>     @DropUnknownIndexes = 0,
>     @DropTablesRemovedFromProduct = 0,
>     @UpdateFillFactor = 1;
> ```

> **PostgreSQL:**
> ```sql
> CALL "SchemaSmith"."TableQuench"(
>     '{{ProductName}}',
>     '[{{AuditLogTable}}]',
>     FALSE,  -- p_WhatIf
>     FALSE,  -- p_DropUnknownIndexes
>     FALSE,  -- p_DropTablesRemovedFromProduct
>     TRUE    -- p_UpdateFillFactor
> );
> ```

> **MySQL and MariaDB:**
> ```sql
> CALL SchemaSmith_TableQuench(
>     '{{ProductName}}',
>     DATABASE(),  -- p_DatabaseName: the target database
>     '[{{AuditLogTable}}]',
>     0,  -- p_WhatIf
>     0,  -- p_DropUnknownIndexes
>     0   -- p_DropTablesRemovedFromProduct
> );
> ```

The same pattern works for views. Define the token, then pass it to the procedure:

```json
{
  "ScriptTokens": {
    "OrderSummaryView": "<*SpecificIndexedView*>dbo.vw_OrderSummary",
    "ActiveOrdersView": "<*SpecificMaterializedView*>reporting.active_orders"
  }
}
```

**IndexedViewQuench** (SQL Server):

> ```sql
> EXEC SchemaSmith.IndexedViewQuench
>     @ProductName = '{{ProductName}}',
>     @IndexedViewSchema = '[{{OrderSummaryView}}]',
>     @WhatIf = 0,
>     @UpdateFillFactor = 0,
>     @TemplateName = '{{TemplateName}}',
>     @SchemaName = '';   -- the iteration's schema in a schema template; '' otherwise
> ```

**MaterializedViewQuench** (PostgreSQL):

> ```sql
> CALL "SchemaSmith"."MaterializedViewQuench"(
>     '{{ProductName}}',
>     '[{{ActiveOrdersView}}]',
>     FALSE,  -- p_WhatIf
>     TRUE    -- p_UpdateFillFactor
> );
> ```

You can also pass the full schema tokens (`{{TableSchema}}`, `{{IndexedViewSchema}}`, `{{MaterializedViewSchema}}`) to quench all objects of that type, but the specific-object pattern is more common in migration scripts where you need one table or view to exist before proceeding.

> **Legacy SQL Server tier:** these tokens hand your script JSON, which the built-in quench procs shred with `OPENJSON` (compatibility level 130+). If you shred a model-payload token in *your own* SQL on a below-130 database, `OPENJSON` parse-errors — use the [XML twin](script-tokens.md#model-payload-xml-twins) (`{{AuditLogTableXml}}`-style per-object tags, or `{{TableXml}}`) and XQuery `.nodes()`/`.value()` instead, gated behind `{{CompatibilityLevel}}`. The XML shape shreds at every compatibility level.

**TableQuench parameters.** The parameters, in declared order, with the default a direct call gets when it leaves one out. A named call (`@Name = …` on SQL Server, `p_Name := …` on PostgreSQL) can set any of them; the positional PostgreSQL form above sets the first six and relies on the defaults for the rest. MySQL and MariaDB have no parameter defaults: the six positional arguments are the whole signature.

| Parameter | SQL Server | PostgreSQL | MySQL / MariaDB |
|---|---|---|---|
| ProductName | Required | Required | Required |
| DatabaseName | -- | -- | Required (second) |
| TableDefinitions (JSON) | Required | Required | Required |
| WhatIf | `0` | `FALSE` | Required |
| DropUnknownIndexes | `0` | `FALSE` | Required |
| DropTablesRemovedFromProduct | `1` | `TRUE` | Required |
| UpdateFillFactor | `1` | `TRUE` | -- |
| RebuildPolicyMode | `'NEVER'` | `'NEVER'` | session variable |
| RebuildPolicyThreshold | `NULL` | `NULL` | session variable |
| RebuildPolicyOnOrderMismatch | `0` | `FALSE` | session variable |
| DropSchemaBoundDependents | `0` | -- | -- |
| CdcFilegroup | `NULL` (unmanaged) | -- | -- |
| CdcSupportsNetChanges | `NULL` (unset) | -- | -- |
| OnlineApply | `'OFF'` | `'OFF'` | session variable |
| OnlineApplyMaxDuration | `NULL` | -- | -- |

The by-absence drops of columns, foreign keys, check constraints, statistics and product-owned indexes are not parameters of the wrapper: on SQL Server and PostgreSQL it leaves them at the inner procedures' defaults (all on), and on MySQL and MariaDB it passes them on. On MySQL and MariaDB the rebuild policy and `OnlineApply` reach the procedures through session variables SchemaQuench sets before its own calls (`@ss_rebuild_policy_mode`, `@ss_rebuild_policy_threshold`, `@ss_rebuild_policy_on_order_mismatch`, `@ss_online_apply`); a direct call that sets none gets `NEVER`, which can never elect a rebuild. A PostgreSQL direct call with `OnlineApply` on queues its `CONCURRENTLY` statements for the caller to run afterwards -- SchemaQuench does that after its own calls, not after yours -- so leave it `OFF` in a direct call.

**View parameters.**

| Parameter | IndexedViewQuench (SQL Server) | MaterializedViewQuench (PostgreSQL) |
|---|---|---|
| ProductName | Required | Required |
| Definitions (JSON) | Required | Required |
| WhatIf | `0` | `FALSE` |
| UpdateFillFactor | `0` | `TRUE` |
| TemplateName | Required | `''` |
| SchemaName | Required (`''` for a regular template) | `''` |

`TemplateName` and `SchemaName` scope the "removed from product" detection to the calling template and, in a schema template, its iteration, so parallel iterations never drop each other's views. The `{{TemplateName}}` token resolves in template scripts; a regular template passes `''` for the schema.

**When to use direct calls:** When a migration script needs a table or view to exist before it can run -- for example, bootstrapping an audit table in a Before Script before inserting migration tracking data, or ensuring a materialized view is deployed before populating dependent tables.

---

## Migration Script Tracking

SchemaQuench remembers what it has already run, so you never have to worry about a migration script executing twice. Migration scripts (scripts in the `Before`, `BetweenTablesAndKeys`, `AfterTablesScripts`, and `After` slots) are tracked in a table SchemaSmith maintains in each target database. On SQL Server and PostgreSQL it is schema-qualified as `SchemaSmith.CompletedMigrationScripts`. MySQL and MariaDB have no schema-inside-database concept, so the same table is named `SchemaSmith_CompletedMigrationScripts` there -- the same flattening `SchemaSmith_KindleStamp` and `SchemaSmith_StatusMessages` use.

| Column | Description |
|--------|-------------|
| `ProductName` | The product name from `Product.json`. |
| `QuenchSlot` | The slot the script belongs to. |
| `ScriptPath` | The relative path of the script within the template. |
| `template_name` | The template the script ran under. |
| `schema_name` | The per-iteration schema for a schema template. Empty for a regular template, and always empty on MySQL and MariaDB, where schema templates do not apply. |
| `QuenchDate` | Timestamp when the script was executed. Before 2.5 it was named `CompletedAt` on MySQL and MariaDB; the next deploy renames it, keeping its values. |

Those five identity columns -- `ProductName`, `QuenchSlot`, `ScriptPath`, `template_name`, and `schema_name` -- are what make a tracking row unique, so the same script is recorded separately per template and per tenant schema. SQL Server and PostgreSQL enforce them as the primary key. MySQL and MariaDB carry an auto-increment `Id` primary key instead and enforce the same five columns as a unique index, with prefix lengths on `ScriptPath` and `schema_name`.

**Names that are nearly the same.** Template names are compared exactly, so `Resume` and `Résumé` each have their own records. On SQL Server, MySQL and MariaDB, two cases need a word:

- A template that is respelled, with no other template of the old name in the package, keeps its records, and its scripts do not run again.
- A script recorded only for a product name the database reads as this one's, such as `Shop` for `shop`, is not run, and each deploy and preview warns: `Before scripts not run, because SchemaSmith.CompletedMigrationScripts records them for product 'Shop', which the database reads as 'shop': 'Migs/one.sql'.` If `Shop` is another product, give the script a file name it does not use. If it is this product's earlier name, set `ProductName` in those records to the present one.

### Execution rules

- On each quench run, SchemaQuench checks which scripts in each slot have already been recorded.
- Scripts that appear in the tracking table are skipped.
- Scripts that don't appear are executed, and on success a tracking entry is inserted.

### The [ALWAYS] suffix

Scripts whose file name ends in `[ALWAYS]` (uppercase, just before the `.sql` extension) run on every quench regardless of tracking. Anywhere else in the name (`[ALWAYS] 01 Grants.sql`) the marker is ignored and the script runs once, and `--Validate` warns (`SS-ALW-001`):

```
001_SeedReferenceData [ALWAYS].sql
002_RefreshPermissions [ALWAYS].sql
```

`[ALWAYS]` scripts are never recorded in the tracking table.

### Common [ALWAYS] Patterns

**Refreshing PostgreSQL materialized views** -- SchemaQuench deploys materialized view *definitions* via the MaterializedViewQuench procedure, but it does not refresh their data on every deployment. If your materialized views need periodic refreshing, use an `[ALWAYS]` script in the `After Scripts` folder:

```sql
-- After Scripts/001_RefreshMaterializedViews [ALWAYS].sql
REFRESH MATERIALIZED VIEW CONCURRENTLY "reporting"."active_orders";
REFRESH MATERIALIZED VIEW CONCURRENTLY "reporting"."monthly_summary";
```

The `CONCURRENTLY` keyword allows the refresh to happen without locking out concurrent reads -- but it requires a unique index on the materialized view. If your view has no unique index, drop the `CONCURRENTLY` keyword (which will block reads during refresh).

This runs on every deployment, keeping your materialized view data current with the underlying tables. For views that are expensive to refresh, consider gating the refresh with a condition or scheduling it outside of deployment.

### Ordering

Migration scripts within each slot execute in **alphabetical order by filename**. Use numeric prefixes to control execution order:

```
001_CreateStagingTable.sql
002_MigrateData.sql
003_DropStagingTable.sql
```

### Obsolete entry cleanup

When SchemaQuench processes a slot, it compares the tracking table entries against the scripts currently present in the package. Entries for scripts that no longer exist in the package are automatically removed.

Only entries that name exactly this product and this template are removed. After either is respelled, the obsolete entries under the old spelling stay, which does no harm.

### Forcing re-execution

To force a tracked script to run again, either delete the corresponding row from the migration tracking table in the target database (named per engine as above), or rename the script file (tracking is by path, so a renamed script is treated as new).

### When a run is stopped

A run-once script is recorded only once it has run to the end. If the deploy stops partway through one (a failed statement, Ctrl-C, the process killed), the script is not recorded, and the next deploy runs it again in full, from its first statement. Statements it had already completed are not undone: measured on SQL Server and PostgreSQL, a script stopped during its second statement kept its first.

Killing the process ends the client, not necessarily the statement the server is running. Measured on PostgreSQL: after a hard kill, the UPDATE the script was running carried on to the end and committed on the server, though the statement after it never ran; on the other engines it can as well. A second deploy is refused while that statement runs (see [Overlapping Deploys](#overlapping-deploys)), but once it ends, the next deploy runs the whole script again. So write a run-once script to be safe to run twice.

### When the record cannot be read or written

The run-once record is only as good as the deploy login's access to it, so SchemaQuench treats a problem with the table as a reason to stop rather than a reason to guess:

- **Cannot read the record.** Before a tracked slot runs, SchemaQuench reads which of its scripts are already recorded. On PostgreSQL, MySQL and MariaDB, only an absent table reads as "nothing has run yet" -- a database that was never kindled, because kindling is switched off. Any other failure, such as a login with no `SELECT` on the table, stops the run before the slot, worded here as MySQL and MariaDB name the table: `Cannot read which Before scripts have already run from SchemaSmith_CompletedMigrationScripts. Nothing in the slot was run, because a run-once script would run again.` On SQL Server, where a denied `SELECT` arrives as a message rather than an error, the login's `SELECT` and `INSERT` rights on the table are checked first, and a login without both is stopped before the slot the same way: `Cannot read or record which Before scripts have already run: the deploy login has no SELECT and INSERT on SchemaSmith.CompletedMigrationScripts. Nothing in the slot was run, because a run-once script would run again.`
- **Applied, not recorded.** A script that ran but whose row could not be inserted is reported as failed -- `The script applied, but could not be recorded as run, so the next deploy would run it again` -- and the run fails, so the problem is fixed before a second deploy repeats the script. A duplicate row is not an error.

The grants that satisfy both are `SELECT`, `INSERT` and `DELETE` on the tracking table (plus `USAGE` on the `SchemaSmith` schema on PostgreSQL); the [Datafix Role Grants](datafix-role-grants.md) reference shows them per engine for a least-privilege deploy account.

---

## Transactions in Scripts

SchemaQuench runs scripts on one session and opens no transaction around them. A script may open one, and should end it itself.

- **A script that fails or [skips itself](#script-level-runtime-skip)** with its transaction open: SchemaQuench rolls it back at once. The next script starts clean, and so does a second attempt of an object script.
- **A script that ends with its transaction open:** the scripts after it in the same slot run inside it, and one of them may commit it. If it is still open after the slot's last script, SchemaQuench rolls it back and the deploy fails with exit code `2`. The error names the script that opened it and the scripts that ran after it, because their work is gone too. `--ResumeQuench` runs that slot's scripts again.
- **`SET autocommit = 0`** (MySQL, MariaDB) and **`SET IMPLICIT_TRANSACTIONS ON`** (SQL Server) open a transaction with the next statement, the deploy's own included. Turn them back in the script that sets them.

`--WhatIf` runs no script, so it cannot tell that one leaves a transaction open.

A transaction cannot span two slots: the steps between them run on other sessions too, and would wait for its locks.

## Dependency Retry Loop

You shouldn't have to name your files in dependency order just so they deploy correctly. Scripts in the `Objects`, `AfterTablesObjects`, and `TableData` slots execute using a dependency retry loop rather than simple sequential execution:

1. Execute all pending (not yet quenched) scripts in the slot.
2. For each script, attempt to execute all its batches. If any batch fails, record the error and move on.
3. If at least one script succeeded in this iteration, loop back to step 1 with only the remaining failed scripts.
4. If zero scripts succeeded in an iteration, the loop terminates.

On the **final attempt** (the last pass when errors are reported), failures are logged as errors and the quench fails.

This mechanism allows scripts with interdependencies to coexist in the same folder without requiring a specific naming order. For example, if View B references View A and is alphabetically first, it will fail on the first pass but succeed on the retry after View A has been created.

A script that is unchanged since it last applied is not part of the loop at all -- see [Unchanged Object Scripts](#unchanged-object-scripts).

Each pass is itself a retry loop, and the passes are placed so a script can wait for the tables it needs: the `Objects` slot runs before the table quench and again once missing tables and columns exist, and the `AfterTablesObjects` slot runs after table modifications and again after the `AfterTablesScripts` slot. Only that last pass reports what still fails as an error. This handles cases where a view or function references a table column that doesn't yet exist on the first pass. See the [Database Quench Sequence](#database-quench-sequence) for where each pass sits.

---

## Unchanged Object Scripts

Most of a package does not change between two deployments, yet every view, function, procedure and trigger script used to run again on every quench. Each run was harmless on paper -- `CREATE OR ALTER` and its equivalents leave an unchanged object as it was -- but it still rewrote the object, invalidated cached plans, fired DDL triggers, and on MySQL and MariaDB, where a module is a `DROP` and a `CREATE`, briefly removed it. SchemaQuench now records what each object script left behind and runs it again only when something has moved.

**What is recorded.** After an `Objects` or `AfterTablesObjects` script applies, SchemaQuench stores two hashes in the `SchemaSmith.ScriptStamp` table on the target database (`SchemaSmith_ScriptStamp` on MySQL and MariaDB), keyed by product, template and the script's path within the package: a hash of the script text, and a hash of the engine's own rendering of the object the script created (`sys.sql_modules` on SQL Server; `pg_get_viewdef`, `pg_get_functiondef` and `pg_get_triggerdef` on PostgreSQL; `SHOW CREATE` on MySQL and MariaDB -- with a trigger's enabled state and a module's `sql_mode` included where the engine keeps them apart). A script is stamped only when it comes from a folder declared with an `ObjectType` and contains exactly one `CREATE` of a view, function, procedure, trigger or event, or a MariaDB package's specification and body together, so the rendering is of the object it declares; any other script runs every time, as before.

**When a script runs again.** On the next quench the script is skipped only when both hashes still match: the text is as it was, *and* the server still renders the object as the last run left it. Edit the script and it runs. Change the object by hand on the server -- an `ALTER`, a disabled trigger, a dropped and recreated view -- and the rendering no longer matches, so the script runs and puts the declared definition back. Drop the object and it runs. A skipped script is logged as `Unchanged, not re-run`, recorded as `unchanged` in the change audit, and counted as `Unchanged (object scripts)` in the deployment summary, separately from the scripts that ran.

**A view whose table changes.** A view takes its table's columns when it is created. When a deploy changes a table, every view script that names it runs after the change, and so does a view that reads such a view, whether the script was unchanged or had already run earlier in the deploy. Write the script so it can run twice (`CREATE OR ALTER VIEW` on SQL Server, `CREATE OR REPLACE VIEW` elsewhere); a plain `CREATE VIEW` that already ran is left, with a warning.

**What is never skipped.** A script whose name ends in `[ALWAYS]` runs on every quench, as it always has, and so does a script carrying a `-- SchemaSmith: AlwaysRun` comment anywhere in its text -- the opt-out for a script with side effects whose object may well be unchanged. A script from a folder declared without an `ObjectType` (a custom folder) is never stamped. `RunScriptsTwice` runs every script twice, as before: it exists to prove scripts re-run cleanly, which a skipped script cannot. A script is stamped only when it creates exactly one view, function, procedure, trigger or (on MySQL and MariaDB) event; a `CREATE` inside a comment or a string literal does not count, so a header comment showing how to schedule a procedure is harmless. On MySQL and MariaDB one batch may create several of them; it is stamped with all of them, so a hand change to any brings the script back. A MariaDB package counts as one object when one script creates its specification and its body. A script that creates only one of the two runs on every quench, because creating the specification again drops the body. Scripts in the sequential slots (`Before`, `BetweenTablesAndKeys`, `AfterTablesScripts`, `After`) are migration scripts and keep their own run-once tracking. A WhatIf run reads the stamps and reports a script it would skip as `SKIP (unchanged)`, but records nothing; a script that uses query tokens is always previewed as would-apply, because WhatIf does not resolve the tokens and so cannot compare the text. Set `Target:SkipUnchangedObjects` to `false` to run every object script on every deployment; while it is off nothing is stamped, so the first deploy after turning it back on runs everything once. A stamp that cannot be written -- a login without rights on the table -- is logged once and the deploy continues; the scripts simply run again next time.

> **A module the engine rewrites is still unchanged.** The rendering is compared only with the engine's own earlier rendering of the same object, never with the script text, so an engine that reformats a body, expands a `*` or re-quotes identifiers does not cause a re-run. Only a rendering that differs from the one recorded after the script last applied does.

## Changed Triggers and Routines on MySQL and MariaDB

MySQL and MariaDB replace a trigger, procedure, function or MariaDB package by a `DROP` and a `CREATE`. If the server then refuses the `CREATE`, the old object is already gone. So before a changed script runs, SchemaQuench gives the server the new definition under a name made for that deploy, `SchemaSmith_Check_` and 32 characters, and drops that again.

**When the server refuses it**, the script is not run. The object stays as it was, with its grants, the log says `The server refused the new definition of trigger ...`, and the deploy ends with exit code `2`.

**A trigger's table is locked for the check.** A second trigger on the table would fire too, so the check holds `LOCK TABLES ... WRITE` on it for the moment it takes. If another session holds the table, the deploy waits for it, as it would for the `DROP TRIGGER` itself. With `Target:LockTimeoutSeconds` unset it waits as long as the server lets it, by default a year on MySQL and a day on MariaDB, so a deploy can seem stuck there. Set `Target:LockTimeoutSeconds`: when that time is up the deploy fails, names the script and the setting, and the trigger is still in place.

**The right it needs.** Locking takes `LOCK TABLES` and `SELECT` on the database: `GRANT LOCK TABLES, SELECT ON db.* TO ...`. Without it no lock is taken. MariaDB finds the same errors by trying the new trigger over the old one. On MySQL the deploy makes an empty copy of the table under that name, tries the new trigger on it and drops the copy. If no copy can be made either, for instance because the account may not create a table, MySQL finds only errors of syntax: a trigger that names a column its table does not have is then lost, and the deploy logs a warning, with the grant, before it runs the script.

**What it costs.** One more `CREATE` and `DROP` for each script that runs over an object that is there: about 20 ms a script on our test servers. An [unchanged script](#unchanged-object-scripts) does not run and costs nothing, so give each script folder its `ObjectType`; without one, every script of the folder runs on every deploy.

**A trigger keeps its place in the firing order.** Triggers for the same table, time and event fire in the order they were created in, so one that is created again would go last. SchemaQuench reads the order before a script runs, and before a [rebuild](configuration.md#rebuildpolicy) of the table, and gives the new trigger its old place. Where the script says `FOLLOWS` or `PRECEDES`, the script decides. After a script that still changed the order, the log warns and names the two triggers.

A trigger can already be out of place, from an earlier deploy or a change by hand. A deploy and its preview then warn when a script says `FOLLOWS` or `PRECEDES` another trigger and the server has it on the other side. To put it right, stop writes to the table and move the clause: where `b` says `FOLLOWS a` and fires before it, write `PRECEDES b` in the script of `a`, take the clause out of `b`, and deploy once. Or drop the trigger the warning names and deploy again, and repeat until no warning is left, since with three triggers or more the next one may be out of place then. Check the rows written in between. Without either clause SchemaQuench cannot know which order you meant and says nothing, so write one wherever the order matters.

**What the check does not cover.**

- A run that is killed between the script's `DROP` and `CREATE`, or between a table's rebuild and its triggers' scripts, leaves the object missing until the next deploy runs the script again. A trigger then goes last in the firing order, unless its script names its place.
- A hand-written script that does more before its `CREATE` than drop that object and `SET` variables runs as written, without a check. So does one that drops and creates a view; use `CREATE OR REPLACE VIEW`.
- On MySQL before 5.7.23, on MariaDB before 10.2.17, and where the server has `automatic_sp_privileges` off, a routine or package is tried over the one that is there, which finds errors of syntax.
- A script's own event is tried over the event that is there, which finds errors of syntax.
- `--WhatIf` sends no definition to the server, so it does not find such an error. When it lists a changed object script, the log says so.

When a script does drop its object and then fails, the log says that the object is gone.

**What a killed run leaves.** A run killed during the check can leave an object named `SchemaSmith_Check_` and 32 characters, `0` to `9` and `a` to `f`. The next deploy drops every object with such a name and says so; a table that holds rows stays, and the log names it. No deploy gives out a name twice, so an object of your own is never taken for one, as long as you do not name it that way.

## Preserved Permissions

Some changes can only be made by replacing an object: a table whose declared shape needs a rebuild is replaced under its own name, and an indexed view or materialized view whose definition changed is dropped and created again. The replacement is built from the package, and the package does not declare who may read the table or what its columns are documented as -- so everything of that kind used to be gone after the deploy, with a successful exit code.

**What is carried.** Before the drop or the swap SchemaQuench captures what sits on the object and is not in the package, and puts it back once the replacement exists:

| Engine | Carried across |
|---|---|
| SQL Server | `GRANT` and `DENY` on the object and its columns, `WITH GRANT OPTION`, an owner set on the object (`ALTER AUTHORIZATION`), and extended properties on the object and its columns |
| PostgreSQL | the ACL on the relation or routine and on each column, the owner, and `COMMENT ON` the object and its columns; around a table rebuild, the ACL on the sequence of a `serial` or identity column too |
| MySQL, MariaDB | the grants on a procedure or function, and on a MariaDB package and its body; on MariaDB 13.1 and later each `DENY` on them |

MySQL and MariaDB key a table's grants, and a MariaDB `DENY` on a table or view, by name, so a rebuilt table keeps them without help; only what sits on a routine is lost by a `DROP`, and only that is captured. A routine's `DENY` is put back before its grants, so the routine is never granted without it.

**Where it applies.** Around a table rebuild, around the drop and re-create of an indexed view (SQL Server) and a materialized view (PostgreSQL), around a module dropped so a change can apply and then re-created from the package -- a schema-bound view or function blocking a column change ([`DropSchemaBoundDependents`](configuration.md#dropschemabounddependents)) or a changed function (SQL Server), and a view, materialized view or SQL-standard routine over a column whose type changes (PostgreSQL) -- and around any object script that drops its own procedure, function or view before creating it, or its MariaDB package -- the `DROP PROCEDURE IF EXISTS ... CREATE PROCEDURE` form that MySQL and MariaDB require, or the same shape on another engine. A script that alters in place (`CREATE OR ALTER`, `CREATE OR REPLACE`) loses nothing and needs nothing.

**Default privileges (PostgreSQL).** `ALTER DEFAULT PRIVILEGES` gives a new object grants of its own, and the replacement is a new object. SchemaQuench takes off what they give a role that did not have it on the old one, so a `REVOKE` you ran stays in force. One exception: where the script that creates a view or routine holds a `GRANT` itself, what default privileges give the object stays.

**When the deploy stops in between.** A module dropped for a column change gets its grants back as soon as the deploy stops, if the deploy had already created it again. If it had not, the log lists the statements to run once the module is back, because the next deploy creates it without them. A deploy that is killed or loses its connection can do neither.

**What you see.** The log names the object as its permissions are put back, and the run manifest records a `reapplied` row for it. Under `WhatIf` the manifest records `wouldReapply` instead; around a rebuild or a view's re-create the statements are printed, and for an object script the log says `Would re-apply the grants on <module> after <script>` (`the grants and denies` when a MariaDB `DENY` is among them).

**When they cannot be read or put back.** If reading what sits on the module fails (SchemaSmith's helper for it is missing, denied or raises), the script is not run, so nothing is dropped: the script fails with `Could not read the grants on <module> before its script dropped it (…), so the script was not run …`, naming what to grant (on SQL Server, `EXECUTE` on SchemaSmith's routines and `VIEW DEFINITION` on the module; on PostgreSQL, `USAGE` on the `"SchemaSmith"` schema; on MySQL and MariaDB, `EXECUTE` on the database; or, where the helpers are missing, one deploy with kindling on). On MariaDB 13.1 and later a routine's denies are read the same way, and a failed read stops the script the same way (`Could not read the denies on <routine> …`; see Limits). On SQL Server a module's signatures are read the same way before any script that changes it, and a failed read stops that script the same way (`… would come back unsigned`). If putting them back fails after the script ran, the script fails (`The script applied, but the grants its DROP took off <module> could not be put back …`). On PostgreSQL the put-back is also recorded in `"SchemaSmith"."ChangeAudit"`; a deploy login without `INSERT` on it still gets the grants back, and the run logs `Could not record the re-apply on <module> in the change audit …` at Info, so the deployment summary does not list that object. On every engine, a data fix (`UpdateTables` false) whose account cannot read the change audit also gets the grants back, and only the summary misses the object; a run that updates tables and cannot read the audit ends Incomplete, saying the audit could not be read. A script whose grants or signatures could not be put back is not run a second time in the run and is not recorded as done, so the next run (or `--ResumeQuench`) runs it again; its error lists what was lost (`Put them back by hand:`, or `Sign it by hand:`, followed by the statements; on SQL Server that is every `GRANT`, `DENY`, owner and extended property read from the module). That run alone read them, so the next run finds the module without them and cannot restore them: run the listed statements. On SQL Server a module is still signed again when its grants could not be put back. Under `WhatIf` a script that would be refused is not shown as applied, and the target fails at the final object pass, after the table changes are shown, as the deploy does. A refused script is reported with the slot's other failures at the final object pass; when the target fails at an earlier step first (a Before slot whose run-once record the login cannot read, say), the refusal is logged then, with its remedy, after the error that failed the target (that error is what the deployment summary records), and one a later read cleared is not logged at all. Either way the target fails like any failed script: the rest of the slot's scripts are still tried, the target's later steps do not run, and other targets go on, or stop, as the template's `ContinueOnDatabaseFailure` (or, for a schema template, `ContinueOnSchemaFailure`) says. A script that changes its module in place (`CREATE OR ALTER` on SQL Server, `CREATE OR REPLACE` on PostgreSQL and MariaDB) drops nothing and never reads the grants, so it is the way round a grants refusal where the rights cannot be granted (not a signatures refusal: changing a SQL Server module in place still drops its signatures, so they are read either way); MySQL has no such form for a routine, whose script always drops it.

**Limits.** An extended property value is written back as text. On MySQL and MariaDB a routine's grants are read from `mysql.procs_priv` by a SchemaSmith routine that runs with the rights of the account that installed the helpers, not the deploying account's. When that account cannot read it, the run says so, at Info, and the deploy continues without the grants. Grant the installing account `SELECT ON mysql.procs_priv` to keep a routine's grants across its script. On MariaDB 13.1 and later a routine's `DENY` is read from `mysql.global_priv` by the same routine, and that table also holds every account's password hash. Unlike the grants, a `DENY` that cannot be read stops the script (`Could not read the denies on <routine> before its script dropped it …`), because running it would remove the `DENY` without a word and let the denied account call the routine. Grant the installing account `SELECT ON mysql.global_priv` where that is acceptable, or change the script to the `CREATE OR REPLACE` form (for a package, of both its specification and its body), which keeps the `DENY` and reads nothing. Where a package's specification and body are in two scripts, what sat on the body is put back after the script that creates the body. Before MariaDB 11.4 a data fix (`KindleTheForge` false) puts a package's grants back only with helpers this version or later installed: with older ones the script ends with the error above and its list of statements, so deploy once with kindling on first.

---

## Column Changes

Changing a column that already holds data is where a declarative deploy earns its keep, and where the engines differ most. Some changes the engine makes in place; some SchemaQuench can only make by replacing the column or the table; a few it refuses, because the only way through would lose something it cannot put back. The tables below say, per engine, which path each change takes and what comes down and goes back up around it. A rebuild of the whole table is a separate decision, off by default, documented under [RebuildPolicy](configuration.md#rebuildpolicy); the online forms of these statements are under [OnlineApply](configuration.md#onlineapply).

### SQL Server

| Change | Path | Taken down and put back |
|---|---|---|
| Type, length, precision, scale, nullability, collation, sparse | In place: `ALTER TABLE … ALTER COLUMN` | Keys, indexes, foreign keys and check constraints over the column are dropped and created again in one transaction with the change, with the exceptions under [Keys on a changing column](#changed-keys-and-constraints). Full-text indexes, statistics and defaults are dropped first and created again by later steps of the same run. A longer `VARCHAR`, `NVARCHAR` or `VARBINARY` keeps its keys and indexes. A CDC capture instance is not rotated: SQL Server carries an in-place change into the change table. |
| `NOT FOR REPLICATION`, `ROWGUIDCOL`, a dynamic data mask | In place, each as its own `ALTER COLUMN`: an option coming off is taken off before any definition change, and one going on is added after it. A mask is part of the definition change when there is one, so the column is never without it | Indexes and constraints over the column stay in place, and CDC is not rotated. A `ROWGUIDCOL` is taken off before a definition change and put back after; a mask the package keeps is restated in the change itself. Setting or keeping a mask needs `ALTER ANY MASK`. A mask change also drops and re-creates a computed column that reads the column, as in the computed-column row below, and counts as a column change under [Schema-Bound Dependents](#schema-bound-dependents). |
| Default | Drop and re-create the default constraint | -- |
| Computed column expression | Drop and re-create the column | Indexes and statistics over it, as above. |
| Identity removed, a definition change on a column declared `AnsiPadding: false` | Replace: a new column is added, the data copied, the old column dropped and the new one renamed into place | The dependents above; a CDC capture instance is rotated, since the change table cannot follow a replaced column. The column comes back last in column order, which only a rebuild can correct. |
| Identity added, column set added or removed | Drop and re-add the column: its values are not copied, and an identity column is numbered afresh as it is added | The dependents above, and the CDC rotation and column order of a replaced column. |
| New column | Added by the missing-column step | A CDC capture instance is rotated, unless the column is computed: SQL Server captures a computed column as NULL. |
| Renamed (`OldName`) | `sp_rename`, before any other change | -- |
| Removed from the package | Dropped under `DropColumnsRemovedFromProduct` | Foreign keys and indexes over it first. |
| Column order | Only by a [rebuild](configuration.md#rebuildpolicy) | A rebuild is refused for a temporal, change-tracked, replicated, CDC-enabled, ledger or partitioned table (the table itself or any of its indexes), one with Always Encrypted columns, and one whose table or column rename has not landed yet. |

A column change under a schema-bound view, function or security policy is governed by [`DropSchemaBoundDependents`](configuration.md#dropschemabounddependents); a changed function or view that schema-bound objects reference is under [Schema-Bound Dependents](#schema-bound-dependents).

> **Refused before the change:** an Always Encrypted change of any kind -- key, algorithm, encryption type, or removing encryption -- because a standard server cannot re-encrypt the data; a type change that one of the column's CDC change tables cannot take, because the capture job for the whole database would stop; a change that needs a capture-instance rotation when the table's two instances are both in use; a column change a schema-bound module blocks -- any such module while `DropSchemaBoundDependents` is off, one the package does not declare when it is on, and an encrypted one either way; and a change `OnlineApply: Require` has no online form for. Each fires before any of the column's dependents is dropped or the column is changed, and says what to do; it names the column, or the table for the capture-instance limit, or the module for a schema-bound refusal. Earlier steps of the same run may already have applied, such as table and column renames, new tables and columns, and tables dropped by absence.

### PostgreSQL

| Change | Path | Taken down and put back |
|---|---|---|
| Type, nullability, default, collation, storage, compression, identity options | In place: `ALTER TABLE … ALTER COLUMN` -- a type with `SET DATA TYPE`, where the engine's own assignment cast converts the rows, or [an exact cast](#column-type-changes-on-postgresql) in a `USING` clause where it has none; a collation change goes through the same `SET DATA TYPE` | For a type change: [what reads the column](#column-type-changes-on-postgresql): views, routines, policies, triggers, rules and publications. Indexes, foreign keys, check constraints, exclude constraints and statistics over the column that the package modifies are dropped and created again later in the run, and ones it removes are dropped by absence. A replica identity index is released ahead of a nullability change when the package moves the replica identity off it. |
| Generated expression | Drop and re-add the column below PostgreSQL 17; `SET EXPRESSION` in place on 17 and later | Where the column is dropped, what reads it, as above, and the grants and comment on the column. |
| Type of a generated column | Drop and re-add the column | The same |
| `STORED` to `VIRTUAL` or back (PostgreSQL 18) | Drop and re-add the column | The same |
| Plain column becoming generated | Drop and re-add the column, in one transaction, once the server accepts the expression. Declared `VIRTUAL` below 18, it stays plain and a downgrade is recorded | The same |
| Generated column becoming plain | A `STORED` column: `DROP EXPRESSION`, values kept (PostgreSQL 13 and later); below 13 the column is dropped and re-added empty, reported through the [unsupported-feature policy](engine-compatibility.md#version-adaptive-code-generation). A `VIRTUAL` column (PostgreSQL 18) is dropped and re-added empty | -- |
| A generated column that reads a changing column | Dropped, re-added by the index pass | -- |
| Renamed (`OldName`) | `ALTER TABLE … RENAME COLUMN`, before any other change | -- |
| Removed from the package | Dropped under `DropColumnsRemovedFromProduct` | What reads it and the package declares comes back as declared; see [A column you remove](#a-column-you-remove-on-postgresql). |
| Column order | Only by a [rebuild](configuration.md#rebuildpolicy) | A rebuild is refused for a table in a publication, one that inherits or is inherited from, a partitioned one or a partition of one, and one whose table or column rename has not landed yet. |

> **Refused before the change:** a column that changes type, or is dropped and added again, while a view, routine, materialized view or row-level security policy the package does not declare reads it, and a column you remove while anything the package does not declare reads it. The message names each one, and it fires before anything is dropped or changed. Earlier steps of the same run may already have applied, such as table and column renames and new tables and columns. For a type PostgreSQL will not cast on its own, the engine refuses the statement itself; see [Column Type Changes on PostgreSQL](#column-type-changes-on-postgresql) for the `Before`-script pattern that supplies the `USING` clause.

### MySQL and MariaDB

| Change | Path | Taken down and put back |
|---|---|---|
| Type, character set, collation, nullability, default, comment, `ON UPDATE`, invisibility, SRID | In place: `ALTER TABLE … MODIFY COLUMN`, one statement per table. Invisibility needs MySQL 8.0.23 or MariaDB 10.3, and SRID needs MySQL 8.0; where the engine lacks one -- MariaDB has no SRID attribute at any version -- it is left off and reported through the [unsupported-feature policy](engine-compatibility.md#version-adaptive-code-generation) | For a type, character-set or collation change, the foreign keys on the column and the ones pointing at it are dropped first and created again by the foreign-key pass -- except a widening the engine makes with the key in place (a `VARCHAR` or `VARBINARY` made longer on the same side of 255 bytes): always on MySQL, and on MariaDB only before the releases that refuse any change to a key column (MDEV-31086). On the MariaDB versions affected by MDEV-35630, a type change on a column that follows a `STORED` generated column takes every foreign key on the table down and back. |
| Generated column added, removed or switched between `VIRTUAL` and `STORED` | Drop and re-add the column, in one statement | The column comes back last in column order. A column that stops being generated comes back without its values. |
| Renamed (`OldName`) | `RENAME COLUMN` on MySQL 8.0 and MariaDB 10.5.2 and later, `CHANGE COLUMN` below them, before any other change | On MySQL a declared functional index (8.0.13 and later) that reads the column is dropped ahead of the rename and rebuilt over the new name, and a declared generated column that reads it is re-stated in the same statement. MariaDB carries both across a rename itself. |
| Removed from the package | Dropped under `DropColumnsRemovedFromProduct` | Foreign keys that reference it first. |
| Column order | A [rebuild](configuration.md#rebuildpolicy); or, when `OnOrderMismatch` asks for one and [OnlineApply](configuration.md#mysql-and-mariadb) is on, `MODIFY COLUMN … AFTER` in place instead -- except a table with a generated column, which is still rebuilt, and a system-versioned table (MariaDB) or one with an expression default below MySQL 8.0.13, which is not moved in place either and whose rebuild is refused (next column), so the deploy stops | A rebuild is refused for a partitioned table and one whose table or column rename has not landed yet, on both engines; on MariaDB for a system-versioned table or one with an application-time period (seen from MariaDB 11.4, where the catalog first reports periods); and on MySQL below 8.0.13 for a table with an expression default. |

On a system-versioned MariaDB table, MariaDB itself refuses a column change (error 4119) unless [`SystemVersioningAlterHistory`](configuration.md#systemversioningalterhistory) is `KEEP`, which lets the change through and rewrites the stored history to match.

> **Refused before the change:** a type, character-set or collation change under a foreign key the package does not declare -- another product's, or one made by hand -- which would be dropped and never put back; on MySQL, a rename blocked by a functional index or generated column the package does not declare; a `DataDirectory` move, which the engine cannot do in place; and on MariaDB, the removal of `IsSystemVersioned`, because `DROP SYSTEM VERSIONING` would purge the table's row history. Each names the object. The foreign-key refusal fires before any key is dropped and the rename refusal before any column is renamed; the rename refusal runs only on a live deploy, so WhatIf does not show it. The foreign-key, `DataDirectory` and `IsSystemVersioned` refusals fire under WhatIf too; the `IsSystemVersioned` one fires after the run's column changes, which a live deploy has already made by then. Earlier steps of the same run may already have applied, such as table and column renames and new tables and columns.

---

## Schema-Bound Dependents

SQL Server will not alter a module while a schema-bound object references it: a view or function created `WITH SCHEMABINDING`, a CHECK constraint, a computed column or an indexed view that calls it locks it in place, and `CREATE OR ALTER` fails with error 3729. On the other engines a function change never locks a dependent, so this section is SQL Server only.

**What the deploy does.** When a changed function or view is refused that way, SchemaQuench lists the dependents from the catalog, drops the ones the package declares, applies the change, and puts them back in the same run:

| Dependent | Counts as declared when | Put back by |
|---|---|---|
| A schema-bound view or function | the package scripts it, normally in the `SchemaBound Views` or `SchemaBound Functions` folder | the deploy, right after the change |
| A CHECK constraint | the table's JSON declares it | the table pass |
| A computed column and the indexes on it | the table's JSON declares the column and every index | the table pass |
| An indexed view | the package declares it | the indexed-view pass, with its permissions re-applied |

A chain is handled deepest-first: a view bound to a view bound to the changed function comes out before the inner one and goes back after it.

**What stops the deploy.** A dependent the package does not declare -- a view someone created by hand, an index on the computed column the JSON does not list -- or an encrypted module, which nothing could recreate. The deploy stops before anything is dropped, and the error names each one and what would make it declared. Nothing is ever dropped on the strength of a name match alone.

**What you see.** The log names each dependent as it is dropped and the manifest records it as `dropped`; under `WhatIf` the run lists what it would drop as `wouldDrop`, or warns that it would stop and why. An unchanged module is never altered, so none of this happens on a deploy that changes nothing.

**A column under a schema-bound security policy.** A row-level security policy created `WITH (SCHEMABINDING = ON)` holds the columns its predicates pass, so changing one of them is refused the same way (SQL Server 2016 and later). The catalog describes a policy in full, so it does not need to be in the package: the deploy scripts it, drops it before the column changes, and creates it again right after with its predicates, state and `NOT FOR REPLICATION` setting. The drop, the column changes and the create are one transaction, so a deploy that fails or is stopped part-way leaves the policy in force and the columns as they were, and no session reads the table while the policy is off: the tables being changed are locked until the last column change is done. Run such a deploy when they can be held.

SQL Server alters no memory-optimized table inside a transaction. When the template has one, the policy still comes off and back, but without the transaction: rows it hides can be read while the columns change, which the deploy and its preview warn of, naming the policy (with `--ExitNonZeroOnWarning` that is exit code `1`). A deploy that is killed there leaves the policy off until the next deploy, which creates it again before it does anything else to the tables. If it cannot, the log names the policy and says why. Deploy again soon after such a stop, and make these changes when nobody else reads the table.

The manifest records it as `dropped` and `created`; under `WhatIf`, as `wouldDrop`.

**A masked column that is copied.** A table rebuild copies every column, and a column that loses `IDENTITY`, or changes while declared with `AnsiPadding` `false`, is replaced by a copy. SQL Server shows an account without `UNMASK` masked values, and the copy would store them, so the deploy is refused, naming the column, before it copies anything. Grant the deploy account `UNMASK`; `db_owner` has it. `--WhatIf` shows the same refusal.

**A replaced column in a table under a security policy.** Removing `IDENTITY` from a column, or changing one declared with `AnsiPadding` `false`, copies its values to a new column. A filter predicate would hide rows from that copy, for `sysadmin` and `db_owner` too, so the deploy switches every enabled policy on the table off for the copy and on again in the same transaction. No session reads the table while they are off. The deploy account needs `ALTER ANY SECURITY POLICY` and `ALTER` on the policy's schema; without them the deploy stops there and the column keeps its values.

A policy that reads a column you remove from the package cannot be created again without it, so the deploy and its preview stop before anything is dropped, exit code `2`, and name the policy. Change or drop it in a `Before` script.

---

## Column Type Changes on PostgreSQL

PostgreSQL will not change a column's type while a view, materialized view, SQL-standard routine (`BEGIN ATOMIC` or `RETURN`, PostgreSQL 14) or row-level security policy reads the column. The same goes for a column that has to be dropped and added again, such as one that becomes generated: PostgreSQL would drop whatever reads it. SchemaQuench takes each of them down before the change, the views that read those views included, and puts it back in the same run: views and routines by their scripts and materialized views by the materialized-view pass, each with its grants, owner and comment. Each is recorded as `dropped` in the manifest.

**A policy is never off for longer than the change.** It goes back as the package declares it in the same transaction as the column change. If PostgreSQL does not accept it over the new column, the change is undone and the deploy fails with the policy in force.

A dependent the package does not declare could not be put back, so the deploy stops before anything is dropped and the error names it. Add it to the package, or drop it in a `Before` script.

Three dependents need no declaring, because the catalog describes them in full: a trigger whose `WHEN` clause or `UPDATE OF` list reads the column, a rule that does, and a publication whose row filter or column list does (PostgreSQL 15). The deploy scripts each one, takes it down before the change and puts it back after it -- a trigger or rule with its enabled state and comment -- and records both steps in the manifest. Grants on the column itself are put back too.

### A column you remove on PostgreSQL

`DROP COLUMN` in PostgreSQL takes everything that reads the column with it. SQL Server, MySQL and MariaDB leave a view or trigger in place, and it fails the next time it is used; on PostgreSQL it would be gone. So when you remove a column from the package and something the package does not declare still reads it, the deploy stops before anything is dropped, exit code `2`, and names it: a view, materialized view, SQL-standard routine, trigger, rule, a policy of a table the package does not declare, or a publication that filters on the column. `--WhatIf` stops the same way, and accepting the drop under [`DestructiveChangePolicy`](configuration.md#destructivechangepolicy) accepts the column only.

- **To drop it with the column,** put the `DROP` in a `Before` script: `DROP VIEW IF EXISTS reporting.v_orders;`. A view whose script you deleted from the package is such a view, because no deploy drops a view for having no script.
- **To keep it,** put it in the package, written so that it no longer reads the column. It is then created again in the same deploy, with its grants.

A policy of a table the package declares does not stop the deploy, because [the package decides that table's policies](table-json.md#row-level-security-policies-postgresql). A materialized view this template deployed and no longer declares goes with the column, unless [`DropViewsRemovedFromProduct`](configuration.md#dropviewsremovedfromproduct) is off. An index or a foreign key over the column goes with it, as on every engine, and the log names it. When that is another table's foreign key and the package does not declare it, the line is a warning, because nothing puts the key back.

**A type PostgreSQL will not cast on its own.** PostgreSQL converts the existing values with its own assignment casts. Where none exists, SchemaQuench writes the cast itself when it is exact, so that it keeps every value or fails: `text`, `varchar` or `char` to `smallint`, `integer`, `bigint`, `numeric` without a precision, `boolean`, `uuid`, `json`, `inet`, `macaddr` or an enum, and `boolean` to `integer`. The same goes for an array of these and for a domain over them. A value the new type cannot hold fails the deploy with exit code `2`, and the column keeps its type.

Any other cast could change a value without an error: `text` to `numeric(10,2)` rounds, `text` to `date` drops a time, `text` to `jsonb` drops a repeated key, `integer` to `boolean` makes every number but `0` true. There the deploy fails with `column "placed_on" cannot be cast automatically to type date`. Say how to convert in a template `Before` script, which runs before the table pass: change the column there with `USING`, and guard it so it does nothing once the column has its new type. The table pass then finds the column already declared and leaves it alone.

```sql
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
             WHERE table_schema = 'public' AND table_name = 'orders' AND column_name = 'placed_on' AND data_type = 'text') THEN
    ALTER TABLE public.orders ALTER COLUMN placed_on TYPE date USING to_date(placed_on, 'DD.MM.YYYY');
  END IF;
END $$;
```

Declare the new type in the table's JSON as usual.

---

## Changed Keys and Constraints

A key, constraint or unique index is a promise about the rows, and the rows already in the table may not keep the new version of it. So when the package changes one, SchemaQuench keeps the old one in force until the declared one is in its place. If the stored rows refuse the declared one, the deploy fails with exit code `2` and the table still has the old one: correct the rows and deploy again.

| What changed | SQL Server | PostgreSQL | MySQL, MariaDB |
|---|---|---|---|
| Primary key | One transaction per table, in step 17 | One transaction, in step 17 | One `ALTER TABLE`, in step 17 |
| Unique constraint or unique index | One transaction per table, in step 17 | One transaction, in step 17 | One `ALTER TABLE`, in step 17 |
| Any other index | -- | -- | One `ALTER TABLE`, in step 17 |
| Check constraint | One transaction, in step 17 | One `ALTER TABLE`, in step 17 | One `ALTER TABLE`, in step 17 |
| Exclude constraint | -- | One transaction, in step 17 | -- |
| Foreign key | One transaction, in step 23; [off from step 20](#rows-a-changed-foreign-key-would-refuse) when the package writes rows | One transaction, in step 23; [off from step 20](#rows-a-changed-foreign-key-would-refuse) when the package writes rows | Rows checked first, then dropped and added, in step 23 |

The step numbers are those of the [Database Quench Sequence](#database-quench-sequence). "Any other index" is one that is not unique, full-text and spatial ones included: on MySQL and MariaDB a change the server refuses leaves the old one. On SQL Server and PostgreSQL such an index is dropped and created again. With [OnlineApply](configuration.md#onlineapply) on, PostgreSQL builds or validates the declared one beside the old one first and then swaps the two.

**Foreign keys on a replaced key.** On SQL Server and PostgreSQL the foreign keys that reference a replaced key are dropped with it and put back in the same transaction when the new key covers the same columns, whether the package declares them or not. When the rows refuse the new key, they stay as they were too.

**A full-text key (SQL Server).** The unique index a full-text index is built on cannot be replaced in a transaction, because full-text DDL refuses one. SchemaQuench counts the rows first and refuses the change before the full-text index or its key is touched.

**Keys on a changing column.** A column's type, length or collation cannot always change with its keys in place, so they come off for the change, and the change itself can make rows collide: two times on one day become one `DATE`, and `a` and `A` become one value under a case-insensitive collation.

On SQL Server the keys, unique indexes, foreign keys and checks on the changing columns come off, the columns change, and all of them go back in one transaction. Nobody can write a row they would refuse meanwhile, and a deploy that stops leaves the table as it was or fully changed. A `VARCHAR`, `NVARCHAR` or `VARBINARY` that only gets longer, and not `MAX`, keeps its keys and indexes throughout; only the foreign keys on it, and an index whose filter reads it, come off and go back.

- **What it costs.** It is one transaction for all the tables whose columns change in the deploy. Each stays locked from its first change until the last one is done, and the transaction log holds all of it. Measured with an `INT` primary key and a unique column of a million-row table becoming `BIGINT`: the deploy took about a quarter longer than when the steps ran one by one, the table was locked for nearly all of the change (about 30 seconds), and the log file grew to twice the size (1,160 MB instead of 584 MB), so leave room on the log drive. If one change fails, all of them are undone.
- **Indexes the package does not declare** go back as they were, with their options, when the settings keep them ([`DropUnknownIndexes`](configuration.md#dropunknownindexes) off). If the changed values break a unique one, the deploy fails and the column changes are undone. An index whose key column becomes a type no key can have, such as `VARCHAR(MAX)`, cannot go back, nor can one on a computed column that is dropped and added again: the log warns and names it. XML, spatial and JSON indexes the package does not declare do not go back.
- **What stays outside the transaction.** SQL Server changes no memory-optimized table inside a transaction, and a column that changes online under [`OnlineApply`](configuration.md#onlineapply) `Require` must not hold its table. The keys and checks on such a table are off from the change until step 17, and its foreign keys until step 23. The other tables in the deploy keep theirs. A key or check over a computed column that is dropped and added again is also off until step 17. A full-text index comes off before the transaction when the column it indexes, or the key it uses, has to change, and is made again in step 17: no full-text search works meanwhile, and after a deploy that failed the next good one makes it. The key itself goes back in the transaction.

What happens to rows that collide depends on the engine:

- **SQL Server, MySQL and MariaDB** count the rows first. When the changed column would leave a key the rows break, the deploy stops before that step changes anything, and the log names each key with its count.
- **PostgreSQL** counts the rows for a changed foreign key first. Everything else on the column -- its keys, checks and exclude constraints, and the generated columns that read it with theirs -- goes back in the transaction that changes the column, so rows that refuse one of them undo the column's change as well.

SQL Server and MySQL and MariaDB also stop for a `NULL` in a column that becomes `NOT NULL`, and for a foreign key whose two sides would no longer match in type or collation. MySQL and MariaDB check a column's rows this way when a foreign key on the table has to come off for the change; SQL Server checks each declared key on the column. SQL Server also puts back a foreign key the package does not declare, when the deploy keeps such keys ([`DropForeignKeysRemovedFromProduct`](configuration.md#dropforeignkeysremovedfromproduct) off), or refuses the change when that key could not fit the changed column.

**If the deploy fails afterwards.** On MySQL and MariaDB, and on SQL Server where it stays outside the transaction above, a foreign key taken off for a column change goes back on in step 23, so any failure in between used to leave the table without it. The key is recorded before it comes off and put back before the run ends, over the changed column:

- When stored rows break it, it still comes back, guards every row written from then on, and the log warns about it. While those rows are there, every later deploy that declares the key fails with exit code `2`.
- When the table it references has no key for it at that point, or its two columns do not match because the deploy stopped between them, the log names the key. It stays recorded in `RebuildSetAsideForeignKeys`, and a later deploy puts it back once it reaches step 23.

The same holds on every engine for the foreign keys other tables hold against a table that is [rebuilt](configuration.md#rebuildpolicy). The rebuilt table's own foreign keys are not put back when the deploy fails: the next deploy that succeeds adds them.

**Rows without a parent on MySQL and MariaDB.** These engines do not record that a key was added without a check of the rows, so SchemaQuench does, in `SchemaSmith_RebuildSetAsideForeignKeys`. Later deploys look at the rows again. While some have no parent, a deploy that declares the key fails with `Stored rows break foreign key <name>. See the deploy log.`, and `--WhatIf` warns that it would. For a key the package does not declare, the deploy goes on with a warning each time. The log gives both ways out: a query that finds the rows, and a `DELETE` on that table that accepts them as they are. Once the rows are corrected, the next deploy clears the record by itself.

> **Rows written meanwhile:** a count sees the rows that are there when it runs. A row another session writes between the count and the change is not seen, and can still make the change fail after the key came off. Stop writes to the table for the deploy where that matters.

**When the key is still off.** `--WhatIf` reads the rows of a key a stopped deploy left off, on every engine. If some have no parent it warns `The deploy would fail` and gives a query that finds them. It reads the rows as they are now, so a script of the package that corrects them first is not taken into account.

**What the log says.** `--WhatIf` prints the same count as a warning that begins `Would refuse`, and changes nothing; rows alone do not change its exit code. A key whose two sides would differ in type or collation is refused whatever the rows, so the preview then ends with exit code `2`. It counts only where a deploy counts first; a replacement made in one transaction or statement is tried only by the deploy.

| Engine | Line per key | Error |
|---|---|---|
| SQL Server | `… as declared: <n> row(s) …; the column, its keys and its checks stay as they are` | `Stored rows or column types break a unique index, foreign key, check or NOT NULL as declared; nothing was changed. The log above names each.` |
| PostgreSQL | `Refused: foreign key … as declared: <n> row(s) would have no matching row in the referenced table once its columns change type; nothing was changed` | `Stored rows break a changed foreign key on a column changing type; nothing in this step was changed. See the deploy log for the keys and counts.` |
| MySQL, MariaDB (column change) | `Refused: … as declared: <n> row(s) …; nothing was changed` | `A key on a changing column would be lost; nothing was changed. See the deploy log for the keys and why.` |
| MySQL, MariaDB (changed foreign key) | `Foreign key … as declared: <n> row(s) have no matching row in the referenced table; the key as it is stays` | `A changed foreign key was refused and kept as it is. See the deploy log for the keys and why.` |

"Nothing was changed" is about the step that stopped. Earlier steps of the run, such as new tables and columns, have already applied.

### Rows a changed foreign key would refuse

The rows a package delivers fit its foreign keys as declared, not the form a key had before. What happens to a changed key while they are written depends on the engine.

**SQL Server and PostgreSQL.** The old key comes off just before step 20 and the declared one goes on, checked against every row, in step 23. A key comes off when `DataDelivery` writes to its table or to the one it references; with a script in the `AfterTablesScripts` or `TableData` slot to run, every changed key does, because nothing says which tables a script writes to. Any other changed key keeps its place until step 23. The log, and `--WhatIf`, name each one:

```
  Taking foreign key [dbo].[Orders].[FK_Orders_Customers] off until the table data is in; it is then added as declared
```

If the deploy fails in between, or the rows refuse the declared key, the old key is put back before the run ends. Rows already stored may break it. It then comes back without a check of those rows, still guarding every row written from then on, and the log says so. While those rows are there, every later deploy that declares this key tries to validate it and fails, and `--Drift` reports it. Correct the rows, or declare `"Validated": false` to keep it as it is:

```
WARNING: Foreign key [dbo].[Orders].FK_Orders_Customers is back as it was before this deploy, and not validated: stored rows break it, and every deploy that declares this key fails until they fit. Once they do, the next deploy validates it, or run: ALTER TABLE [dbo].[Orders] WITH CHECK CHECK CONSTRAINT [FK_Orders_Customers];
```

A deploy that is killed or loses its connection cannot put the key back. The key stays recorded in `RebuildSetAsideForeignKeys`, the table has no such key until the next deploy, and that deploy adds the declared one, or puts the old one back if it fails too. With [OnlineApply](configuration.md#onlineapply) on, PostgreSQL adds the declared key `NOT VALID` in step 23 and validates it afterwards; rows that refuse it there leave the declared key in place, not validated, instead of the old one.

**MySQL and MariaDB.** The old key stays while rows are written, because dropping a key and adding one are separate statements that cannot be undone together. Rows it refuses fail the deploy. When the package's rows need the new form, drop the old key in a `BetweenTablesAndKeys` script; step 23 adds the declared one after the data:

```sql
-- BetweenTablesAndKeys/010_DropOldOrdersKey.sql (MySQL, MariaDB)
SET @drop_key = IF(EXISTS (SELECT 1 FROM information_schema.TABLE_CONSTRAINTS
                            WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'Orders'
                              AND CONSTRAINT_NAME = 'FK_Orders_Customers' AND CONSTRAINT_TYPE = 'FOREIGN KEY'),
                   'ALTER TABLE Orders DROP FOREIGN KEY FK_Orders_Customers', 'DO 0');
PREPARE drop_key FROM @drop_key;
EXECUTE drop_key;
DEALLOCATE PREPARE drop_key;
```

The script runs once per database, and does nothing in a new one, whose keys do not exist yet. From its drop until step 23 the table has no such key, and if the deploy fails in between it stays that way until a deploy succeeds.

### Moving rows the old key refuses

A script in the `BetweenTablesAndKeys` slot runs while the old key or constraint is still in force, apart from the two exceptions at the end of this section. Most data fixes do not notice: they correct rows for the new rule. One that writes rows the *old* rule refuses, such as a second row per customer when the unique key grows from `customer_id` to `customer_id, region`, has to take the old one off itself:

```sql
-- BetweenTablesAndKeys/010_SplitByRegion.sql (SQL Server)
IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UQ_Customer' AND parent_object_id = OBJECT_ID('dbo.Customer'))
  ALTER TABLE dbo.Customer DROP CONSTRAINT UQ_Customer;

INSERT INTO dbo.Customer (customer_id, region, name)
SELECT customer_id, 'EU', name FROM dbo.Customer WHERE region = 'US';
```

The deploy then finds the declared key missing and creates it. From the script's drop until then the table has no such key, and if the rows refuse the new one it stays that way until they are corrected.

**Where the old key is already off.** A table this deploy has [rebuilt](configuration.md#what-a-rebuild-costs) has its old keys, checks and foreign keys, except for a few on the columns that changed. On SQL Server the keys on a changing column are back by then, except on the tables [Keys on a changing column](#changed-keys-and-constraints) names. On MySQL and MariaDB, a foreign key that came off for a column change is off. A script in this slot can write a row there that breaks one of them, and the deploy then fails.

---

## Signed Modules

`ALTER` strips a SQL Server module's signatures, and the private key that made them cannot be read, so a signature cannot be scripted into a package. On SQL Server the deploy looks at a module's signatures (`sys.crypt_properties`) before its script runs, and after the change applies it signs the module again with every certificate or asymmetric key whose private key is encrypted by the database master key, which the server can use without a password. The manifest records that as `resigned` (`wouldResign` under `WhatIf`).

A key whose private key is absent or password-protected cannot be used that way. The change still applies, and the run warns by name that the module needs signing by hand. An unchanged module is never altered, so its signatures are never touched.

---

## Table Ownership

Dropping by absence is only safe if SchemaQuench knows which tables are its to drop. A database holds tables from more than one product, tables a DBA made by hand and tables another tool manages, and "not in this package" describes all of them. So SchemaSmith marks what it deploys, and every by-absence drop, and every refusal to touch someone else's table, reads that mark. This is the model behind `DropTablesRemovedFromProduct`, `DropIndexesRemovedFromProduct`, `DropUnknownIndexes` and `PreventDrop`.

**Becoming owned.** On the first deploy that finds a declared table physically present, SchemaQuench marks it with the product's name -- on SQL Server as a `ProductName` extended property on the table; on PostgreSQL as a row in `SchemaSmith.ProductOwnership` naming the product, the template and the object; on MySQL and MariaDB as a row in `SchemaSmith_ProductOwnership` naming the product, the database and the object, with its template column left empty. The mark is written during the table work of that run, after the table exists, and refreshed on every run while the table is in the package; the sticky [`PreventDrop`](configuration.md#preventdrop) marker lives beside it. A memory-optimized SQL Server table, which cannot carry extended properties, is recorded in `SchemaSmith.ProductOwnership` instead. Indexes are marked the same way, and by declaration rather than by who built them: every index the package declares carries the mark once it exists, whether this run created it or found it already in place. On SQL Server an index on a memory-optimized table carries none. An index on a declared table that the package does not declare, and that carries no mark, is unknown.

**Another owner's table.** Before the table step creates or renames anything, it reads the owner of every table the package declares -- under its new name, or under its `OldName` when the rename has not happened yet -- and refuses the deploy if any owner is a different product. On SQL Server and PostgreSQL the refusal reads:

```
One or more tables in this quench are already owned by another product
```

preceded by one line per table: `Table [dbo].[Orders] owned by different product. [Billing]` on SQL Server, and on PostgreSQL the same line with the deploying product added, `Table public.orders owned by different product. [Billing] <> [Shop]`. MySQL and MariaDB name one conflicting table instead: `Table orders is already owned by another product: Billing`. The refusal fires under `--WhatIf` too, and because it runs before the missing-table step, the table step of a refused deploy has renamed, added and dropped nothing. A mark whose table no longer exists, because someone dropped it by hand, refuses nothing: the deploy creates the table and records it as its own, and a preview and the deploy both name the product whose mark is cleared. While the table exists, its mark refuses any other product as before. Steps that run ahead of it, such as Setup scripts and object scripts, have already run on a live deploy. To hand a table from one product to another, change its mark on purpose -- the extended property or the ownership row -- with a migration script.

**The product's exact name counts.** A deploy drops a table, an index, an indexed view, an event, or a key by absence only when the mark names this product exactly, in the same case, so `Shop` and `shop` in one database leave each other's tables alone. On SQL Server, MySQL and MariaDB, a product whose name changes only in case takes over what it declares, and the mark is rewritten in the new spelling. A table removed in that same deploy still carries the old spelling, so it stays, and the log names it: `Kept table ...: it is recorded for product [Shop], not [shop]`. An index removed in that deploy stays in the same way, and a rebuild of its table is refused while it is there, because a rebuild carries only declared indexes. PostgreSQL reads the respelled name as another product and refuses. The mark holds up to 100 characters.

**What reads the mark.**

| Control | What it looks at |
|---|---|
| `DropTablesRemovedFromProduct` | A table recorded for this product's exact name that no template of the product declares in that database. A table owned by another product, or by nobody, is never a candidate. |
| `DropIndexesRemovedFromProduct` | An index recorded for this product's exact name, on a declared table, that the package no longer declares. |
| [`DropUnknownIndexes`](configuration.md#dropunknownindexes) | An index on a declared table that the package does not declare and this product does not own -- one made by hand or by another tool. An index this product owns that the package removed is `DropIndexesRemovedFromProduct`'s, so a table that turns that off keeps it. Off by default, because nothing in the package could put it back. |
| [`PreventDrop`](configuration.md#preventdrop) | The marker stored with the ownership mark, read even after the table has left the package. |
| [`ShouldApplyExpression`](#a-gate-that-turns-off-an-existing-object) | A gate that is false makes an owned object "not declared", and the controls above treat it as removed. |

Ownership is reconciled against the live catalog each run: a mark whose table is gone is pruned, and a table the [recyclebin hook](recyclebin.md) moves elsewhere loses its `ProductName` property on SQL Server so the recycled copy is not treated as the product's. **Shared databases.** Two templates of one product can deploy to the same database. A table belongs to the product while any of its templates declares it there, so a template drops a table by absence only when no template of the product declares it in that database. Moving a table from one template to another keeps its rows, and a run limited to some templates with `Target.Templates` leaves the other templates' tables alone. Before the first template deploys, SchemaQuench lists every template's databases (and a schema template's schemas) to know which templates share one. A template whose databases cannot be listed yet, because they are named in a database or in data that an earlier template creates, is listed again after each template deploys; until then its tables are kept in every database, and a warning names a template whose databases could still not be listed at the end. A template with `RequireAtLeastOneTarget: true` that matches no database is treated the same way: the deploy fails for it, with exit code `2`, and the other templates keep its tables, views and events. A template's drop pass looks at the product's tables in the schemas it declares tables in on SQL Server and PostgreSQL (a schema template: the schema it is deploying), and in its database on MySQL and MariaDB.

**One table in two templates.** Each template takes what its own file leaves out as removed from the product, so two different definitions of one table would drop each other's columns, indexes and constraints, and two different types would convert a column back and forth. Before the first change to the database, the deploy is refused with exit code `2`, naming both files. Every template of the product that deploys to the database counts, so a run limited to one of them with `Target.Templates` is refused too. Three cases deploy:

- **The two definitions are the same:** the same columns, indexes and constraints, with the same types and options. Their order, descriptions, `VariantName`, the table's `ShouldApplyExpression`, `DataDelivery`, `OldName`, and the settings `PreventDrop`, `RebuildPolicy`, `OnlineApply` and `Drop...RemovedFromProduct` may differ.
- **Only one of them applies to the database,** by its `ShouldApplyExpression`.
- **The settings keep what a file leaves out.** With `DropColumnsRemovedFromProduct` off, for example, the two files may each have columns the other lacks. The setting that counts is that of the template whose file lacks the part. A column, index or option that both files declare must still be the same in both, and a row-level security policy, which only `PreventDrop` keeps, must be in both without it. Of an [index-only](schema-packages.md) template's tables only the indexes and statistics count.

**Indexed views in a shared database (SQL Server).** An indexed view belongs to the template that declares it, named in its `SchemaSmith_Template` extended property, and a template drops only its own views.

- **Moving one to a template that deploys earlier** keeps the view and its permissions: the new template takes it over in place.
- **Moving one to a template that deploys later** drops it and creates it again, without the permissions granted on it, when the template it left still declares another indexed view. Grant them again afterwards, or from an After script.
- **Two templates should not declare the same view.** With the same definition it is left alone; with different ones each deploy rebuilds it twice, and the last template's definition is the one that stays.
- **Views deployed before 2026.12.0 name no template.** The first deploy records it, without rebuilding the view. A template that finds such a view and does not declare it keeps it and logs a warning naming it; the warning stops once the template that declares it has deployed. If no template does, the warning gives the `DROP VIEW` to run.

On PostgreSQL every ownership row names its template, materialized views' rows included, and each template prunes only its own rows; a table that moves to another template takes its rows, and its indexes' rows, with it on that template's next deploy. A materialized view that moves to another template stays as it is, and its row goes with it. On MySQL and MariaDB the template column of a table or index row stays empty; a scheduled event's row records its template, but its drop by absence is per product and database: an event stays while any template of the product declares it there.

---

## RunScriptsTwice

When `RunScriptsTwice` is `true`, the Objects-slot scripts are executed twice in succession during step 7 of the database quench sequence. On the second pass, all scripts are reset to unquenched and processed through the dependency retry loop again. Both runs must succeed -- if either fails, the deployment fails.

This is an **idempotency testing** tool, not a dependency resolution mechanism. Dependency resolution is already handled by the [retry loop](#dependency-retry-loop), which retries failed scripts as long as progress is being made. RunScriptsTwice answers a different question: "Can my `[ALWAYS]` scripts and object scripts run again safely?"

**When to use:**

- **CI pipelines** -- Verify that `[ALWAYS]` scripts are truly idempotent. If a script fails on the second run, you have caught an idempotency bug before it reaches production.
- **Local development** -- Verify idempotency as you author `[ALWAYS]` scripts.

**When not to use:**

- **Production deployments** -- It doubles the execution time for the object script phase with no production benefit. This is a testing tool.

---

## TrackRunOnceMigrations

When `TrackRunOnceMigrations` is `false`, SchemaQuench treats all migration scripts as if they had the `[ALWAYS]` suffix -- no script is recorded in `CompletedMigrationScripts`, no script is skipped based on prior runs. Every migration script in every slot runs on every deployment.

This flag is the tracking half of the datafix profile -- see [Partial-Package Deployments (Data Fixes)](#partial-package-deployments-data-fixes) for when to flip it and why it pairs with the three other profile flags.

When tracking is off, `PruneObsoleteMigrationTracking` is forced off regardless of its configured value.

---

## PruneObsoleteMigrationTracking

When `PruneObsoleteMigrationTracking` is `true` (the default), SchemaQuench removes entries from `CompletedMigrationScripts` for scripts that no longer exist in the current package. This is correct for full release deployments where the package represents the complete truth.

When `false`, existing tracking entries are left alone regardless of what scripts are in the current package. This setting is relevant for partial-package deployments -- see [Partial-Package Deployments (Data Fixes)](#partial-package-deployments-data-fixes) for the full profile.

This setting is ignored when `TrackRunOnceMigrations` is `false` (no tracking means no pruning), and when the package's `Product.json` sets `PruneObsoleteMigrationTracking` to `false`, as every SchemaShears patch does.

### With Target scope

When `Target.Templates`, `Target.Databases`, or `Target.Schemas` is set, prune is restricted to the iterations that ran in that deployment. A prune pass only examines tracking rows that match the active `(template, schema_name)` scope for each executed iteration -- it does not touch rows belonging to templates, databases, or schemas that were excluded by the filter.

> **Warning:** This scope restriction is correctness-critical, not a limitation. Without it, a deployment scoped to `tenant_newco` would delete tracking rows for `tenant_acme`, `tenant_beta`, and every other schema that was excluded from the run -- those rows are correct records of migrations already applied against scopes you explicitly chose not to touch. The restriction ensures prune behaves like a scoped operation whose boundary exactly matches the `Target` filter. See [Target](#target) for how the filter is configured.

---

## ShouldApplyExpression and Conditional Deployment

`ShouldApplyExpression` is a SchemaQuench feature that lives on the schema package side. Whenever SchemaQuench evaluates a table component that has a `ShouldApplyExpression` set, it resolves any tokens in the expression, runs the expression against the target database, and when the result is false leaves the component out of this deploy: one that does not exist is not created, and one that already exists is dropped (see [A gate that turns off an existing object](#a-gate-that-turns-off-an-existing-object) below). A predicate that evaluates to NULL counts as true, so the component deploys. This means a single table file can declare components that only apply on certain databases, certain environments, or certain server versions -- no per-environment file copies, no branching logic in your deployment pipeline.

See [Schema Packages -- Conditional Application](schema-packages.md#conditional-application) for the JSON shape and worked examples, and [Custom Properties](custom-properties.md) for how to drive `ShouldApplyExpression` values from team-defined metadata.

The same primitive works one level up: a **script folder** can carry a `ShouldApplyExpression` too. Put it on any product- or template-level folder definition (alongside `ServerToQuench` / `QuenchSlot`). Blank deploys the folder as always; a non-blank expression is evaluated against the target and the folder's scripts deploy only when it returns true -- false skips the entire folder (and its sub-folders), logged so you can see why. A folder expression runs as a query against the target: write a bare predicate and SchemaQuench wraps it, or a `SELECT` that returns a number or boolean -- `0`, NULL or no row is false, any other number is true, and a string such as `'false'` fails the deploy. For example, `SELECT CASE WHEN SERVERPROPERTY('EngineEdition') <> 5 THEN 1 ELSE 0 END` keeps a folder off Azure SQL Database. It can read `SERVERPROPERTY` / `@@version`, call an environment-type function your team already has, query a control table, or reference resolved tokens -- **template**-folder gates get the script tokens, `{{ServerMajorVersion}}`, `{{CompatibilityLevel}}` and, on schema templates, `{{SchemaName}}`; **product**-folder gates get a narrower set, below. No folder gate gets a query token. Product folders are evaluated per server; template folders are evaluated per database -- and per schema for schema templates -- so the same folder can deploy to one target and be skipped on another in a single run.

> **Note:** A **product**-folder expression runs against the server's admin connection (the platform's init database -- `master` / `postgres` / `information_schema`), because product-level scripts are server-scoped -- no database is selected yet. Use server-scoped predicates there (server properties, version, edition). Of the resolved tokens, only `{{ServerMajorVersion}}` is available at this scope (the server connection already exists); `{{CompatibilityLevel}}` (a property of a database) and `{{SchemaName}}` (a template-iteration concept) are not, and referencing either reaches the server as literal, unresolved text and fails the deployment rather than silently evaluating to the wrong thing. A **template**-folder expression runs against the actual target database (and schema for schema templates), so it can also query target-database state and use `{{CompatibilityLevel}}` and, on schema templates, `{{SchemaName}}` -- though, like every folder gate, not a query token.

This turns "different folders for different flavors of a target" into a declarative property instead of pipeline branching: a folder gated on `SELECT {{ServerMajorVersion}} >= 800` that deploys only to the MySQL 8.0 and later targets of a package that also serves the 5.7 line, a `Jobs/` folder skipped on Azure SQL (`SELECT CASE WHEN SERVERPROPERTY('EngineEdition') <> 5 THEN 1 ELSE 0 END`), or a `TableData/TestData/` folder kept out of production by your environment predicate.

> **Note:** A folder's `ShouldApplyExpression` must return a number or boolean (or be a bare predicate). If it errors -- a SQL mistake, a missing function -- the deployment fails with a clear message naming the folder, rather than silently skipping it. A gate that quietly dropped schema folders would be the dangerous failure mode, so the engine fails closed. For the same reason a token that has no value in any `ShouldApplyExpression`, on a folder, a table or a component, stops the run before anything changes ([Script Tokens](script-tokens.md)).

### Gating on the target version

The most common gate is "apply this only on a new enough target." The `{{ServerMajorVersion}}` and `{{CompatibilityLevel}}` [script tokens](script-tokens.md#servermajorversion-and-compatibilitylevel) expose the version SchemaSmith already detects, so you write one portable integer comparison instead of each engine's native version SQL. The two are not interchangeable — **gate syntax on compatibility level, gate features on server version**:

```jsonc
// A folder whose scripts use OPENJSON / STRING_AGG — compat-130 syntax.
// Gate on the DATABASE compatibility level, because a modern binary can still
// host a compat-100 database where that syntax parse-errors.
"ShouldApplyExpression": "{{CompatibilityLevel}} >= 130"

// A folder that uses a server-version-only capability. Gate on the binary.
"ShouldApplyExpression": "{{ServerMajorVersion}} >= 16"
```

The tokens resolve per target database, so the same folder deploys to a modern database and skips on a legacy one in a single run. The shipped `Demos/Conditional/SqlServer-CompatLevelGate` demonstrates the compatibility-level gate end to end. See [Script Tokens — {{ServerMajorVersion}} and {{CompatibilityLevel}}](script-tokens.md#servermajorversion-and-compatibilitylevel) for the full syntax-vs-feature explanation and the cross-engine `{{CompatibilityLevel}}` fallback.

On a **product** folder, only `{{ServerMajorVersion}}` is available -- there's no database selected yet at that scope, so `{{CompatibilityLevel}}` doesn't resolve. Gate a product-level folder on the server binary, not the database compatibility level.

### When each gate is evaluated

Every gate is evaluated against a live connection, but not at the same moment or against the same thing. Knowing which is which tells you what a predicate can see.

| Gate | When | Against |
|---|---|---|
| A table, column, index, foreign key, check constraint or statistic (`ShouldApplyExpression` in the table JSON) | At the start of the table work for each database and schema, as the table JSON is parsed into the working set. Script and custom-property tokens in the expression were resolved when the package loaded; `{{ServerMajorVersion}}`, `{{CompatibilityLevel}}` and, on a schema template, `{{SchemaName}}` are substituted for the target before the parse. | The target database. A row whose predicate is false is deleted from the working set before anything is compared. |
| A template folder | Once per database and schema, after the version is detected and before any slot runs. | The target database and schema. Script tokens were resolved when the package loaded; `{{SchemaName}}` and the version tokens are resolved for the target. |
| A product folder | On each server it runs on: a `Before` folder before the `Before` scripts, an `After` folder at the `After Product` step. | The server's admin connection. Script tokens were resolved when the package loaded; `{{ServerMajorVersion}}` is the only token resolved for the server. |
| A `DataDelivery` block | Once per database and schema, at the delivery step, before any content file is read. | The target database. See [Gated deliveries and variants](#gated-deliveries-and-variants). |
| An indexed view, materialized view, event, domain type, enum type or sequence | Inside the procedure that deploys it, per target. | The target database. |

A folder gate is run as a scalar query: write it as a `SELECT` that returns a number or boolean, or as a bare predicate, which SchemaQuench wraps in `SELECT CASE WHEN (…) THEN 1 ELSE 0 END`. No folder gate can use a query token: query tokens are kept out of the load-time pass and are only ever applied to scripts. A component gate is a bare predicate (a leading `SELECT` is stripped). The same test, on each engine:

```jsonc
// SQL Server
"ShouldApplyExpression": "DB_NAME() LIKE '%_dev'"
// PostgreSQL
"ShouldApplyExpression": "current_database() LIKE '%_dev'"
// MySQL and MariaDB
"ShouldApplyExpression": "DATABASE() LIKE '%_dev'"
```

### A gate that turns off an existing object

> **Warning:** A declared component whose expression evaluates false is, for this deploy, not declared. The parse removes it from the working set before any comparison, so nothing downstream can tell it from a component deleted from the package: an existing table the product owns is dropped under `DropTablesRemovedFromProduct`, an existing column under `DropColumnsRemovedFromProduct`, and an index, foreign key, check constraint or statistic under its own `Drop…RemovedFromProduct` flag -- on MySQL and MariaDB the log line reads `Drop index not declared for this deploy`. A gate is a declaration about this target, not a pause. To keep an object on a target where its gate is false, set the matching `Drop…RemovedFromProduct` flag to `false` for that environment, or mark the table [`PreventDrop`](configuration.md#preventdrop).

A folder gate has no such effect: the scripts of a gated-off folder are not run, and their run-once tracking rows are kept, because the scripts are still in the package.

---

## Script-Level Runtime Skip

`ShouldApplyExpression` covers skip decisions that a SQL expression can make from outside the script. When the decision requires logic that can only run from inside the script -- querying row state, checking role membership, branching on a result from a prior batch -- the script raises the sentinel error instead. SchemaQuench recognizes the sentinel as an intentional skip, logs it, and continues the deployment without an error.

### Sentinel constant

```
SCHEMASMITH: SHOULD NOT APPLY
```

The match is trimmed and case-insensitive. The message must be the entire error message -- an unrelated error that merely contains the phrase does not trigger a skip. Any error with a different message still surfaces as a real failure.

### Per-platform raise

| Platform | Raise form |
|----------|-----------|
| SQL Server | `RAISERROR('SCHEMASMITH: SHOULD NOT APPLY', 16, 1)` |
| PostgreSQL | `RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY'` |
| MySQL | `SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY'` |
| MariaDB | `SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY'` |

> **Warning:** SQL Server severity must be ≥ 11. `RAISERROR` at severity ≤ 10 is an informational message -- SchemaQuench does not see it and the script continues executing. Severity 16 is the conventional choice.

### Batch semantics

The sentinel may appear in any batch of a multi-batch script, not only at the top. When the sentinel fires, SchemaQuench stops processing the remaining batches. Earlier batches that already ran are committed -- the engine does not wrap the script in a transaction. The user owns the partial-work semantics. If the script opened a transaction itself and has not ended it, SchemaQuench rolls that transaction back and logs `Rolled back the transaction that <path> left open`.

On SQL Server a batch can run on after an error. A script that raises an error of its own as well as the sentinel, in either order, has failed: the error is logged and the script is not recorded as done.

### Tracking behavior

A migration script (in the `Before`, `BetweenTablesAndKeys`, `AfterTablesScripts`, or `After` slot) that raises the sentinel is recorded in `CompletedMigrationScripts` as completed. It will not be retried on the next deployment. Tracking is per-database and per-schema (for schema templates), so a skip in one database never affects another -- a database with different state re-evaluates the script independently.

### Script surface coverage

| Surface | Sentinel honored |
|---------|-----------------|
| Before / After scripts | Yes |
| Object scripts (procedures, views, functions) | Yes |
| Migration scripts | Yes |
| `[ALWAYS]` scripts | Yes |
| Validation scripts | No -- express N/A through conditional logic inside the validation |
| Tool-generated SQL | No -- use `ShouldApplyExpression` on the component |

For a narrative walkthrough and decision guide (when to use the sentinel vs. `ShouldApplyExpression`), see [Power Workflows -- Runtime sentinel skip](../guide/09-power-workflows.md#runtime-sentinel-skip).

---

## Exit Codes

A pipeline reads one number from SchemaQuench, so each code means one kind of outcome: done, done but not everything asked for, failed for a reason you can fix, a defect, the logs could not be kept, or, under `--Drift`, a target has drifted. This table is SchemaQuench's own; the shared table in the [Configuration Reference](configuration.md#exit-codes) covers every tool and the bare-run case.

| Code | Meaning |
|------|---------|
| 0 | Successful quench, or a passing `--TestConnection`, `--PreviewTargets` or `--Validate` (warnings alone from `--Validate` still exit `0`). All databases quenched, logs backed up. Also a run with no arguments on an install nobody has configured, which prints what to fill in and runs nothing. |
| 1 | Finished, but not everything the package declares is in place: a feature the target lacks was downgraded under `UnsupportedFeaturePolicy: warn`, and the deployment summary lists each one (`--ExitZeroOnDowngrade`, or the setting, makes that `0`); or a `--WhatIf` preview could not check something the deploy would, a `notChecked` row in the summary (a foreign key of a table another session's DDL holds, on MariaDB or MySQL 5.7 without `PROCESS`); or a deploy could not read SchemaSmith's change audit, so whether a feature was downgraded is unknown (`notChecked` on `change audit`, and a warning). `--ExitZeroOnDowngrade` does not turn a `notChecked` into `0`. A `--WhatIf` preview that cannot read the change audit fails the target (exit code `2`): what it would change or refuse is read from there. With `--ExitNonZeroOnWarning` (or the setting), also any run that would have exited `0` but logged a warning; the log then says so and lists them. |
| 2 | Failed for a reason you can fix. A command-line argument was not recognized (nothing runs); a required setting is missing (the product has no `Platform`); the package could not be loaded; a validation script, product script or version check failed, a target was refused or a `TemplateTargets` rule was broken; one or more database quenches failed, in continue mode or not; a `--WhatIf` preview found something the deploy would refuse whatever the stored rows are; the connection to the target was lost mid-deploy; another deploy of the same product held the target ([Overlapping Deploys](#overlapping-deploys)); with `KindleTheForge` false, a target's helpers were missing, out of date or unreadable (no object in it was changed; see [When to set false](#kindletheforge)); a `--TestConnection` / `--PreviewTargets` pre-flight found a connection error, version violation or required-template target miss; or a `--Validate` pass found an Error-severity finding. |
| 3 | Unhandled exception -- a defect in the tool. The exception is in both logs; please report it with them. Also the one exit 3 that is not a defect: the account could not install or replace SchemaSmith's helpers, and the message names what it was doing and the grant (see [Installing the helpers](#installing-the-helpers)). |
| 4 | Unable to back up log files. The quench itself finished successfully; check permissions and disk space in the log directory. A run that did not succeed keeps its own code when its logs cannot be archived. |
| 5 | `--Drift` only: a deploy would change at least one target. A target that failed, so it could not be checked at all, exits `2` instead. See [Drift Checks](#drift-checks). |

---

## Table Data Delivery

Reference data doesn't have to live in a pile of hand-rolled `MERGE` scripts. Declare what each table looks like -- where its rows come from, how the merge should behave, which columns identify a row -- and SchemaQuench delivers the data in foreign-key order, resolving the tricky cases automatically.

Each table that participates in data delivery carries a `DataDelivery` block in its JSON. SchemaQuench walks every table JSON, keeps the ones that declare delivery, orders them by foreign key dependencies, and merges each one using the platform's preferred idiom. Tables without a `DataDelivery` block are left untouched.

See [Schema Packages -- DataDelivery](table-json.md#datadelivery) for the full property reference and examples.

**A deleting delivery refuses a cascading foreign key.** When a delivery whose `MergeType` deletes (`Insert/Update/Delete`) targets a table that another table references with `ON DELETE CASCADE`, data delivery for that database stops before any table is merged, because the deletes would cascade into the other table: `Table <table> uses MergeType=Insert/Update/Delete but is referenced by FK <name> on <child> with ON DELETE CASCADE.` On SQL Server that includes a foreign key that references a unique index instead of the primary key or a `UNIQUE` constraint, and from SQL Server 2019 on an edge constraint with `ON DELETE CASCADE` on either of its node tables: the message then says `edge constraint` instead of `FK`. Change the `MergeType` to `Insert/Update`, or remove the `CASCADE` rule.

### Deleting deliveries need the whole foreign-key picture

The cascade check above reads the foreign keys into the delivered table as the deploy account sees them, and SQL Server, MySQL and MariaDB list a foreign key only to an account with a right on the table that holds it. So a delivery whose `MergeType` deletes is refused when the account cannot see every table that could hold a foreign key into the delivered table, and data delivery for that database stops before any table is merged:

```
Table <table> uses a MergeType that deletes, and this account cannot see every table that could hold a foreign key into it, so it cannot confirm that none would cascade those deletes into a table it cannot see. <grant>, or change MergeType to Insert/Update.
```

| Engine | `<grant>` -- what lets the check see every table |
|---|---|
| SQL Server | `GRANT VIEW DEFINITION to this account in the database and remove any DENY of VIEW DEFINITION or CONTROL`. A member of `sysadmin` or `db_owner` passes as it is. |
| MySQL, MariaDB | `` GRANT REFERENCES ON *.* to this account (or ON `%`.* where the service does not allow a server-level grant), or GRANT PROCESS ON *.* ``. With `PROCESS` the check reads InnoDB's own catalog of foreign keys, which lists every one on the server whatever the account's table rights; that is the grant for an account limited to its own database. Any table right held on `*.*` or on `` `%`.* `` counts too, including one held through a role; a grant on this database alone does not. MySQL 8.0.11 to at least 8.0.28 show that catalog to an account without `PROCESS`, and the check reads it there too, so such an account is not refused this way. |
| PostgreSQL | Nothing. Its check reads `pg_constraint`, which lists every foreign key to every role. |

On MySQL before 8.0.16 InnoDB's catalog does not record a foreign key's delete rule, so the check reads each key's rule from `information_schema`, which shows it only to an account with a right on the key's table. A foreign key from a table the account has no right on is then refused whatever its rule, naming it:

```text
Table `<table>` uses MergeType=Insert/Update/Delete and is referenced by FK `<key>` on `<database>`.`<child>`, whose delete rule this account cannot read: before 8.0.16 MySQL leaves the rule out of InnoDB's catalog, and information_schema shows it only to an account with a right on `<database>`.`<child>`. Deletes could cascade to `<database>`.`<child>`. Grant this account a right on that table (REFERENCES is enough), or change MergeType to Insert/Update.
```

`Insert` and `Insert/Update` delete nothing, so they are never refused.

Only a foreign key with `ON DELETE CASCADE` stops the delivery, wherever its table is. One with `SET NULL` does not: the delete goes ahead and the child's rows keep their place with the key set to `NULL`, in a table the account may not see. One with `RESTRICT` or `NO ACTION` makes the delete itself fail while any child row still refers to the row.

### Gated deliveries and variants

A table's `DataDelivery` block can also be an array of independently-gated deliveries, each with its own `ShouldApplyExpression`. SchemaQuench evaluates every delivery's gate against each database and schema it delivers to, before any content file is read, and every delivery whose gate passes applies -- not just the first match. A delivery whose gate evaluates false is logged as skipped and never touches the table; a delivery whose gate expression itself errors aborts the deployment (fail-closed), the same way a folder-level gate does.

A delivery's gate resolves only [`{{ServerMajorVersion}}` and `{{CompatibilityLevel}}`](script-tokens.md#servermajorversion-and-compatibilitylevel) for version gating (see [Gating on the target version](#gating-on-the-target-version) above), plus `{{SchemaName}}` inside a schema-template iteration -- not the product's script tokens, which a folder gate also receives. A dev/test-only delivery can therefore combine both in one gate -- `"{{CompatibilityLevel}} >= 130 AND DB_NAME() LIKE '%_dev'"` -- without hand-writing the version predicate.

Gate evaluation also runs under `WhatIfONLY`, so a dry run reports the same deliver-vs-skip decisions a real quench would make. The `Insert/Update/Delete` CASCADE-FK check (above) only considers deliveries whose gate is currently passing -- a `Delete` variant that's gated off this run can't abort the deployment over a CASCADE FK it will never execute.

See [Schema Packages -- Multiple Deliveries](table-json.md#multiple-deliveries) for the JSON shape, the three common gating patterns, and the delete-overlap warning for multi-delivery tables that mix `Insert/Update/Delete` with overlapping `MergeFilter`s.

### Two-pass FK-aware delivery

Foreign keys turn "load the data" into a graph problem. SchemaQuench solves it automatically:

1. **Pass 1** -- Tables whose required (NOT NULL) foreign keys all point to already-loaded tables are merged first. Nullable FK columns pointing to tables not yet delivered are **deferred** -- the initial merge inserts rows with those columns NULL so the load doesn't block on a constraint that references a row that doesn't exist yet.
2. **Pass 2** -- After every pass-1 table has been delivered, each deferred table's nullable FK columns are back-filled from the same data. An `Insert` delivery fills only the rows it added in pass 1; a row that was already there keeps what it has.

Two rows with the same match key each get their own reference: they are told apart by their other columns, and rows that differ in nothing but the reference go in whole in pass 2. The order in which the server numbers an identity column the file does not hold is the server's.

Log output tags pass 1 and pass 2 distinctly:

```
  Delivering dbo.Customer (pass 1 - deferred columns as NULL)
  Delivering dbo.Customer (pass 2 - updating deferred FK columns)
```

A circular dependency among NOT NULL foreign keys fails the dependency sort -- SchemaQuench logs the cycle and the quench fails. Make one side of the cycle nullable (or reshape the data model) so delivery can break the loop.

### MergeType options

- `Insert` -- Missing rows inserted. Existing rows and extra rows left alone. The seed-data pattern.
- `Insert/Update` -- Missing rows inserted, changed rows updated. Extra rows left alone. Good for reference tables that environments may append to. What the demo products use.
- `Insert/Update/Delete` -- Full sync. Missing rows inserted, changed rows updated, and target rows not present in the source are deleted.

`MergeType` has no default: a delivery that omits it, or sets `None`, is not run.

**A row that is still referenced is not deleted.** A delete that a foreign key refuses is tried again after the other tables are delivered, so a row can leave its file in the same deploy as the rows that reference it, or as the change that gives those rows another reference. What still references it then, such as a row of a table the package does not deliver, makes the deploy exit `2`. The rows of the file are stored, and none of that table's rows is deleted.

Rows of one table that reference each other can leave together too. MySQL and MariaDB check each row as it is deleted, so there the delivery deletes children before their parents. A row in a cycle, a row that references itself, and a table with a second foreign key to itself have no such order: the reference is set to `NULL` first, which fires an update trigger. Where such a column cannot be `NULL`, these servers can refuse the delete.

A `--WhatIf` run warns `The deploy would fail` for a row that would still be referenced, and names the referencing table, its foreign key and the value. It compares the files with the tables as they are now. Where it cannot tell, for example when more than one delivery of the run fills the referencing table, it says that the reference is not checked.

The chosen idiom varies per platform -- `MERGE` on SQL Server and on PostgreSQL 15 and later (an `UPDATE` plus an `INSERT ... WHERE NOT EXISTS` on an older PostgreSQL target), an `UPDATE`, an `INSERT ... WHERE NOT EXISTS` and a `DELETE` on MySQL and MariaDB -- but the `MergeType` you declare is the same contract everywhere.

### Refused rows

Delivery stores what a plain `INSERT` of the same value stores, and refuses what a plain `INSERT` refuses. Text longer than its column, a number outside its type's range, a date that does not exist, an object or array for a column that holds neither text nor JSON, a broken foreign key, a missing required value, a second unique index that already holds the value: each fails the delivery, and the run exits `2`. Rounding and trimming an engine does on any `INSERT` (`1.239` into `DECIMAL(5,2)`, spaces past the end of a `VARCHAR`) still happen. On MySQL and MariaDB this follows the server's `sql_mode`: with strict mode off, which is not the default, the server itself changes most values to fit.

One SQL Server value is refused although a plain `INSERT` takes it: text with a character its `CHAR`, `VARCHAR` or `TEXT` column's code page does not have. SQL Server stores `?` for it, or a character that looks like it (`a` for `ā`), and says nothing. Make the column `NVARCHAR`, or give it a collation that has the character. A row an `Insert` delivery skips because its key is already there is not refused for its other columns.

MySQL and MariaDB refuse a character that the column's character set does not have, such as Cyrillic text in a `latin1` column, only under a strict `sql_mode`, and otherwise store `?`. A delivery refuses it in both cases and names the row and the column. Under a strict mode the reason can be in the server's own words, such as `Cannot convert 'utf8mb4' character 0xD09F to 'latin1'` on MariaDB. Make the column `utf8mb4`.

A `--WhatIf` run warns of such a character with `The deploy would fail`, on all three. It goes by the column as the package declares it, so also for a table that is not there yet. One case it cannot tell: on MySQL and MariaDB, a new column that states no `CharacterSet` or `Collation` of its own takes them from its table or the database.

A merge script that DataTongs wrote is held to the same on these three engines, whichever release wrote it. SchemaQuench compares its data with the columns of the target before the script's first statement, because DataTongs knows only the columns of the source. A script that only adds rows is not refused for a row whose key is already there, unless the key has such a character. A `--WhatIf` run warns of it with `The deploy would fail`.

The message names the table, the row by its key and its place in the content file, and the column when one value is at fault:

```text
Error delivering dbo.Rate: String or binary data would be truncated ... The refused row: id = 2, row 2 of 3, column code. None of this delivery's rows were stored.
```

To find the row, delivery tries parts of the content again and takes each try back. It stops looking after a minute, and the message then carries the engine's error alone.

Two rows in the content file with the same match key are delivered while the table has no row of that key, and left alone while it holds each of them exactly. In any other case a delivery with `Update` refuses them, even if one of the two is what the table's row holds now: the file does not say which one it should hold. Name `MatchColumns` that tell your rows apart. A `--WhatIf` run warns `The deploy would fail`, in the same words, and goes on. It compares the file with the table as it is now, so it can warn of rows that a script earlier in the same run would put right; the message says so. Two rows whose match column is NULL have the same key. A delete goes by the match columns too, so a table that holds more rows of a key than the file keeps them all; a warning names the key. One row of the file that matches several rows of the table updates them only while they are the same in every delivered column. If they differ, nothing says which of them it is: where one of them holds exactly what the file's row holds, they all stay as they are and a warning names the key; where none does, the deploy refuses the delivery and a preview warns. A merge script that DataTongs wrote is refused in both cases, whichever release wrote it: its own statements would change the rows that differ. The rows of one key are compared one with another, so many of them take long: 2,000 such rows take a few seconds (8 on MySQL 8.0.11), and twice as many four times as long. A large file takes longer on MySQL 8.0.11, 8.0.12 and 8.0.16 and on MariaDB before 10.6, where it is read value by value, most of all where no index starts with a match column: 20,000 rows of three columns took 10 to 24 seconds with such an index and 42 to 69 without on MySQL 8.0.11, and 4 and 9 to 16 seconds on MariaDB 10.2.44. A `MatchColumns` entry that is no column of the table fails the delivery too.

On MySQL and MariaDB a merge script that DataTongs 2026.12.0 or earlier wrote finds rows only by a primary key or a unique index. Where the match columns have neither, it adds a changed row beside the old one, and a deploy and a preview warn of it. Generate the script again, or give the match columns a unique index.

On MySQL and MariaDB a delivery's statements name the index that starts with a match column, if there is one that holds its columns in full. Without one each deploy reads the whole table, however few rows the file has: on MySQL about 4 to 6 seconds for each million rows in the table where the only index on the match column holds just its start. SchemaQuench reads it just before they run: if another session drops it in that moment, the delivery fails, names the index and changes no row, and the next deploy delivers the file. The script SchemaQuench keeps of a failed delivery is a record of what it ran. Do not run it yourself: it can name an index the table no longer has.

**One delivery, one transaction.** A refused row leaves none of that delivery's rows behind, on every engine. Tables delivered before it keep their rows. Two exceptions say so in the message:

- A MySQL or MariaDB table whose engine has no transactions (MyISAM, for one) keeps the rows written before the refused one.
- An `Insert/Update` or `Insert/Update/Delete` table delivered in [two passes](#two-pass-fk-aware-delivery) that is refused in the second keeps the rows the first pass added, with the deferred columns still `NULL`. The next deploy fills them. If the file has two rows with one match key, the rows the first pass added are taken out again instead. The refusal can then be of a row the server stored with another value, as a trigger does: its key alone does not say which row it is.

An `Insert` delivery would skip those rows on the next deploy, so when any of them is refused in the second pass, the rows every two-pass `Insert` delivery of that deploy added are taken out again, and the log names the tables. If another table already references one of them, they all stay, with the column `NULL` where it was not filled, and the log says so.

A delivered row is matched by its key alone. On MySQL and MariaDB one whose key is new, but whose value in another unique index belongs to an existing row, is refused like any other; it does not change that row.

### Triggers during delivery

`MergeDisableTriggers` turns off the triggers that are on, by name, and turns the same ones back on afterwards in the mode they had. A trigger you keep disabled stays disabled. On SQL Server and PostgreSQL the change is part of the delivery's transaction, so a refused row, a cancelled run or a lost connection takes it back.

On PostgreSQL, `MergeDisableRules` does the same for the table's rewrite rules. With either setting, the table's deferrable constraints are checked before the triggers and rules go back on, because PostgreSQL alters no table that has a deferred check waiting.

Only the table's own triggers go off. PostgreSQL enforces foreign keys and deferrable unique and exclusion constraints with triggers of its own, and those stay on, so a row they refuse still fails the delivery. The role that owns the table can deliver this way. On PostgreSQL 12, a partitioned table with row triggers needs superuser for it when the delivery includes the partitions (`MergeUpdateDescendents`), because each partition's copy of the trigger counts as an internal one.

A SQL Server memory-optimized table is the exception to the transaction, because its triggers cannot be changed inside a transaction. They are put back after a refused row, but a connection lost during the merge leaves them off.

MySQL and MariaDB cannot disable a trigger, so there the setting has no effect. A row already in the table exactly as delivered is not written, so its triggers do not fire.

### DataDelivery vs hand-written Table Data scripts

You can use both. For each target database, SchemaQuench first delivers every table with a `DataDelivery` block in FK order, then runs any `.sql` files you dropped into the template's `TableData`-slot folders through the dependency retry loop. Use declarative `DataDelivery` for bulk reference data and keep the script slot for special cases -- conditional seeds, one-off rebuilds, procedural loads.

---

## Checkpoint and Resume

Long deployments fail. Network blips, transient lock timeouts, a migration script that tripped on bad data at step 14 of 20. Without checkpointing, a failure in the final stretch means the next run starts from zero -- re-running every step you've already successfully applied.

SchemaQuench writes checkpoints as it goes. Every completed checkpointed step (see [Checkpoint scopes](#checkpoint-scopes)) and every completed script is recorded to disk. On the next run, already-completed work is skipped and execution resumes at the first incomplete step.

### Enabling resume

```bash
SchemaQuench --ResumeQuench
```

With `--ResumeQuench`, SchemaQuench reads the existing checkpoint files (if any) and skips anything already recorded as complete. Without the switch, the resume logic is off -- every step executes regardless of prior state, and each database the run reaches starts a fresh checkpoint.

### Where checkpoints live

```bash
SchemaQuench --CheckpointDirectory:/var/schemasmith/checkpoints
```

By default, checkpoints live in `%TEMP%/schemaquench-checkpoints` (or the platform equivalent). Override with `--CheckpointDirectory:<path>` when you need them on a specific volume -- for a CI runner with ephemeral temp storage, a shared build server, or a mounted volume that outlives the container. The directory is created if it doesn't exist.

The same value can be set in `SchemaQuench.settings.json` via the `CheckpointDirectory` key. The CLI switch wins if both are present.

Checkpoint files are named by product, template, server (with its port, when `Target:Port` sets one) and database, not by run, so two runs at the same time that share those names write to the same files. The name ends in a short key made from the exact names, so `Shop` and `shop` have a file each on Windows and macOS too. Only `--ResumeQuench` reads them, so that never changes what a run does -- but if you may need to resume one of two concurrent runs, give each its own `CheckpointDirectory`.

### Checkpoint scopes

Progress is recorded per database: one checkpoint file per `{product, template, server and port, database}` combination. A
resumed run enters every template again and each database continues from its own file. Product-level `Before` and
`After` scripts are not checkpointed, so a resumed run runs them again, as every deployment does.

| Step name | What it covers |
|---|---|
| `ValidateBaseline` | Baseline validation script. |
| `EnumTypeQuench` | PostgreSQL enum type deployment. |
| `DomainTypeQuench` | PostgreSQL domain type deployment. |
| `SequenceQuench` | PostgreSQL, SQL Server and MariaDB sequence deployment. |
| `ModifiedTables` | Altering existing columns, computed / generated columns, dropping tables. |
| `IndexesAndConstraints` | Creating missing indexes, check constraints, defaults, statistics. |
| `TableFeatures` | SQL Server table features: Change Data Capture, Change Tracking, FILESTREAM. |
| `TableDataDelivery` | Both passes of FK-aware data delivery for tables with `DataDelivery` blocks. |
| `ForeignKeys` | Creating, modifying, and dropping foreign keys. |
| `MaterializedViewQuench` | PostgreSQL materialized view deployment. |
| `EventQuench` | MySQL and MariaDB scheduled event deployment. |
| `IndexedViewQuench` | SQL Server indexed view deployment. |
| `VersionStamp` | Version stamp script. |

Kindling the helper procedures and adding missing tables and columns are never checkpointed: they rebuild session state the later steps need, so a resumed run always repeats them. Both are safe to repeat.

In addition, each template slot (`Setup`, `Before`, `Objects`, `BetweenTablesAndKeys`, `AfterTablesScripts`, `AfterTablesObjects`, `TableData`, `After`) records the exact scripts that ran, so resumed runs skip each individual script that already succeeded.

### Resuming after the package changed

A checkpoint records names, not content: a step by its step name, a script by the full path it was loaded from, not its path within the template. Nothing in it describes what the package declared when the step ran, and a resumed run does not compare the two. So, between the failed run and the resume:

- A script you add to a slot runs; a script you rename runs under its new path; a script you edit in place, whose old version had completed, is skipped. A package folder reached by a different `SchemaPackagePath` -- a fresh checkout in another directory, say -- matches none of the completed scripts, so each is handled as on a run without `--ResumeQuench`, while the completed steps, recorded by name, are still skipped.
- A table step recorded as complete is skipped even if the table JSON has changed since. The steps that add missing tables and columns are never checkpointed, so a column added to the JSON still arrives; a type changed in the JSON does not, because `ModifiedTables` is skipped.

Resume is for finishing the run that failed, with the fix confined to what failed. After editing anything else in the package, run without `--ResumeQuench` and let the full sequence converge it.

### WhatIf and checkpoints

A `--WhatIf` run does not touch the checkpoint files: it records no progress, and it neither reads nor removes the files a failed deploy left. So a deploy that fails can be previewed and then resumed with `--ResumeQuench`, and the resume continues where the deploy stopped. Combined with `--WhatIf`, `--ResumeQuench` is ignored and says so: the preview covers the whole deploy.

A resume takes up only a checkpoint written by this release or a later one. An earlier SchemaQuench could leave a file nothing should resume -- 2026.12.0 left the file of a run that finished, and 2.8 and earlier one a preview wrote -- so a `--ResumeQuench` that finds such a file sets it aside, says so in the log naming the file, and deploys that database in full, as a run without the switch does.

### Automatic cleanup after success

Checkpoints exist to protect against failures. When the quench completes without error, SchemaQuench deletes the checkpoint files of the databases it deployed. Another database's checkpoint -- a failed deploy of the same product to a different target, with a different settings file -- is left in place, so that deploy can still be resumed. A failed run leaves its checkpoint files in place, ready for the next `--ResumeQuench` invocation.

### Practical resume workflow

A 90-minute deployment to a large production database fails at minute 75 because a migration script hit a transient deadlock. You fix the data, re-run the deployment:

```bash
SchemaQuench --ResumeQuench
```

SchemaQuench reads the checkpoints, repeats the kindling and the missing-table step (they are never checkpointed, and both are safe to repeat), sees that ValidateBaseline, the table modifications, indexes, constraints, and every `Objects`-slot script already succeeded, logs what it's skipping, and picks up at the first incomplete step. Minutes of work instead of starting from the top.

### When to leave resume off

- **Normal, clean deployments** -- The resume flag is opt-in. Without it, every step executes, and at the end the checkpoint files get cleaned up regardless. There's no cost to leaving it off for fast, green runs.
- **CI pipelines that rebuild databases from scratch** -- Each run is a fresh slate, so resume has nothing to do.

Use `--ResumeQuench` when you specifically expect that a prior run may have left partial state -- typically when re-running after a real failure in a non-trivial deployment.

---

## Transactions and Atomicity

A deploy that fails halfway is a question every DBA asks before the first run: what is in the database now? The answer is the engine's, not SchemaQuench's. SchemaQuench opens no transaction of its own on any engine -- the only transactions in a run are the ones the engine wraps around each statement, the ones a few procedures open for themselves, and the ones your own scripts write -- so what a failure leaves behind follows directly from how each engine treats DDL.

> **SQL Server:** each step is one `EXEC` of a procedure, and the procedure runs the statements it generated for a pass as a batch in autocommit: every statement commits as it completes, and a failure ends the step at the failing statement with everything before it kept. Three procedures open a transaction of their own. `RebuildTable` runs its whole destructive sequence -- inbound key drops, the copy, the swap, the drop -- in one transaction with `XACT_ABORT ON`, so a failure at any point, including a lost connection, leaves the original table untouched under its own name. `ExpressionMapAdopt` runs its scratch-copy check in a transaction it rolls back. `BootstrapTableQuench` wraps the drop and re-add of a kindling table's primary key in one. Your scripts are split on `GO` and each batch is sent as written, so a `BEGIN TRAN … COMMIT` inside a batch works as it would in a query window.

> **PostgreSQL:** each step is one `CALL`, and PostgreSQL runs a statement -- DDL included -- as one transaction. Each pass's generated statements run as a `DO` block inside that call, and no procedure catches an error from a change it makes -- the one exception block, in `ExpressionMapAdopt`, wraps only the scratch copy it checks an expression on and always rolls that copy back -- so a failure anywhere in a step rolls the whole step back, a table rebuild included: the shadow table is gone and the original is as it was. The one thing outside that transaction is the work [`OnlineApply`](configuration.md#onlineapply) queues (`CREATE INDEX CONCURRENTLY`, `VALIDATE CONSTRAINT`), which cannot run inside one and is run statement by statement after the procedure returns. Your scripts are split into statements and each is sent on its own, so each commits on its own unless the script brackets them with its own `BEGIN` and `COMMIT`; a `BEGIN ATOMIC` routine body goes as one statement.

> **MySQL and MariaDB:** every DDL statement commits implicitly and cannot be rolled back, so a failed step leaves every statement before the failing one applied, and the procedures do not pretend otherwise. `RebuildTable` orders its work so the irreversible part is as short as possible: the shadow table is built and filled first (a failure, or a deploy stopped there, strands only the `…_SchemaSmithRebuild` shadow; the next rebuild of that table drops it and says so, since it never went live), the swap is one atomic `RENAME TABLE`, and only then are the old table's keys dropped and the old table removed -- a failure there leaves the live table complete and a parked `…_SchemaSmithOld` copy holding the pre-rebuild rows, which a later rebuild of that table refuses to overwrite until you drop it. Data delivery and migration scripts are DML and commit per statement unless the script starts a transaction.

> **A rebuild stopped with no error to show (MySQL, MariaDB).** A deploy that is killed or loses its connection after the swap prints nothing about it, and the deploys after it succeed without mentioning the parked `…_SchemaSmithOld` copy it left. A preview or drift check does not name it either; it shows only a foreign key that still references the copy, as a key to drop and create again (measured on MySQL and MariaDB). On MariaDB the server ends the deploy's session along with its client, so that copy stays until you drop it. On MySQL a session whose statement is still running carries on after its client goes, and usually finishes the rebuild by itself. Either way the live table is complete, and a foreign key the rebuild set aside is put back by the next deploy. A foreign key, and on MySQL a check, can be left in force under a working name such as `ss_1f0c9a7be24d_f1`; the next deploy gives each one the package declares its own name again. A key the package does not declare may instead still reference the parked `…_SchemaSmithOld` copy, because the swap moved it there; after a rebuild stopped past the swap, check the foreign keys that reference a parked copy (`REFERENCED_TABLE_NAME` in `information_schema.KEY_COLUMN_USAGE`), and drop each one and add it again against the live table before you drop the copy. To find leftovers in a database:
>
> ```sql
> SELECT TABLE_NAME FROM information_schema.TABLES
>  WHERE TABLE_SCHEMA = 'your_database'
>    AND (TABLE_NAME LIKE '%\_SchemaSmithOld' OR TABLE_NAME LIKE '%\_SchemaSmithRebuild');
> ```
>
> Before dropping a `…_SchemaSmithOld` copy, check that the live table has the declared shape and at least as many rows: rows written since the swap are only in the live table. Check its triggers too (`SHOW TRIGGERS`): any the copy holds are not on the live table. Then drop it, for example ``DROP TABLE `your_database`.`orders_SchemaSmithOld`;``. A `…_SchemaSmithRebuild` shadow is dropped by the next rebuild of that table, so while the package still rebuilds it the shadow needs nothing from you; a package that no longer rebuilds the table leaves it in place, and you drop it yourself. The rebuild knows its shadow by the comment it gives it, `SchemaSmith rebuild working copy of <table>`. A table under that name without that comment (a table of your own named the table's name cut to its first 45 characters, then `_SchemaSmithRebuild`, or a shadow left by version 2026.12.0 or earlier, which carries no such comment) is never dropped: the rebuild of its table is refused, naming the working names, until you rename or drop it. After the swap the rebuild puts the declared comment back on the table; a deploy stopped at that moment can leave the working copy's comment on the live table, and the next deploy replaces it. A parked copy carries the comment `SchemaSmith rebuild parked copy of <table>` when the rebuild that parked it was this version or later. Until a rebuild runs, a preview or drift check that would rebuild that table lists the shadow as a table it would drop, so a drift check with `--DriftFailOn` including `drop` exits `5` until one real deploy has run. A preview or drift check that would not rebuild the table does not mention the shadow and can report the database clean with it still there (measured on MySQL and MariaDB); the query above finds it either way. A SchemaTongs extraction does not write either one into the package while its table is there (a shadow only when it carries the rebuild's comment; one without it is extracted as a table, with a `WARNING` that it may be a copy an older version left): it names it in a `WARNING`, leaves any file it already has as it is, and extracts a foreign key that references a parked copy as referencing its table, with a `WARNING` naming the key. A trigger on a parked copy is not extracted either, with a `WARNING` naming it: the swap renamed the table, a rename takes the table's triggers with it, so the table has no such trigger until it is created there again, and dropping the copy drops the trigger. A table with one of these suffixes and no table of its own is extracted as before, with a `WARNING`.

**What a failure leaves.** On every engine the result is a database somewhere between the old and the new declared state, with each completed statement -- or on PostgreSQL each completed step -- in place. The log carries the error message -- with the script's path when the failure is in one of your scripts -- and, with `WriteDebugSql` on, the path of the file holding the resolved SQL that was running, for your scripts and the generated steps that write one; see [Where errors are logged](error-codes-and-reporting.md#where-errors-are-logged) and the [Failure triage roll-up](error-codes-and-reporting.md#failure-triage-roll-up). Other databases in the same run continue or stop per [ContinueOnDatabaseFailure](#continueondatabasefailure) and [ContinueOnSchemaFailure](#continueonschemafailure).

**Recovery is a re-run.** Because every step compares the live state with the declared state, running the deploy again after the cause is fixed picks up where the failure left off: what applied is found in place and left alone, what did not is applied. [`--ResumeQuench`](#checkpoint-and-resume) does the same with less work, skipping the steps and scripts the failed run recorded as complete. What neither can do is undo a completed statement; for that, deploy the previous package, as the guide's [rollback chapter](../guide/08-rollback-and-recovery.md#a-platform-note-on-transactional-ddl) describes, with the same per-engine caveat about DDL that this section started from.

---

## Related Documentation

- [Configuration Reference](configuration.md) -- Shared configuration system, CLI switches, environment variables
- [Schema Packages Reference](schema-packages.md) -- Package structure, folder layout, execution order
- [Engine Version Compatibility](engine-compatibility.md) -- Supported versions, the `MinimumVersion` gate, and what adapts to each engine version
- [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md) -- Full walkthrough of schema-per-tenant and database-per-tenant patterns
- [Custom Properties](custom-properties.md) -- The Extensions carrier and how it drives `ShouldApplyExpression`
- [Script Tokens Reference](script-tokens.md) -- Token replacement, advanced tags, automatic tokens
- [SchemaTongs Reference](schematongs.md) -- Extraction tool that creates schema packages
