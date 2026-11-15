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

# The JSON Schema of this version's deployment summary (Summary.json); needs no settings file
SchemaQuench --WriteSummarySchema:deployment-summary.schema.json

# SQL Server
SchemaQuench --ConnectionString:"Data Source=myserver;Initial Catalog=master;User ID=sa;Password=secret;TrustServerCertificate=True;"

# PostgreSQL
SchemaQuench --ConnectionString:"Host=myserver;Port=5432;Database=postgres;Username=deploy;Password=secret;"

# MySQL
SchemaQuench --ConnectionString:"Server=myserver;Port=3306;Database=mysql;User=deploy;Password=secret;"
```

The `--ConnectionString` switch bypasses all `Target` settings and passes the value directly to the platform-appropriate driver.

---

## Configuration Reference

SchemaQuench reads configuration from `SchemaQuench.settings.json` (or the file specified by `--ConfigFile`), environment variables with the `SmithySettings_` prefix, and command-line switches. Later sources override earlier ones. For the shared configuration system see the [Configuration Reference](configuration.md).

### Target Connection Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Target:Server` | string | _(required)_ | Database server hostname or IP. |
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
| `Target:TemplateTargets` | object | `{}` | Per-template target override, keyed by template name: supplies that template's databases (and schemas) for this environment in place of its `DatabaseIdentificationScript` / `SchemaIdentificationScript`. See [TemplateTargets](#templatetargets). |

### Behavior Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `SchemaPackagePath` | string | _(required)_ | Path to the schema package directory or ZIP file. |
| `WhatIfONLY` | bool | `false` | Dry-run mode. Generates SQL without executing. The `--WhatIf` switch turns it on for one run. |
| `KindleTheForge` | bool | `true` | Deploy SchemaSmith helper procedures and the migration tracking table to each target database before quenching. |
| `ForceReKindle` | bool | `false` | Re-deploy SchemaSmith's helper procedures even when the in-database kindle stamp is current. The `--ForceReKindle` switch turns it on for one run. See [ForceReKindle](#forcerekindle). |
| `UpdateTables` | bool | `true` | Apply table structure changes (columns, indexes, constraints, foreign keys) from the schema package. |
| `OnlineApply` | string | `Off` | `Off`, `Prefer` or `Require`: whether a deploy uses the engine's lower-lock forms of index and column changes. A table's own `OnlineApply` overrides it. See [OnlineApply](configuration.md#onlineapply). |
| `OnlineApplyMaxDuration` | int | _(unset)_ | **SQL Server only.** Whole minutes, 1 to 10080. From SQL Server 2019, makes each new index a resumable build. Unset, nothing is resumable. See [OnlineApplyMaxDuration](configuration.md#onlineapplymaxduration). |
| `RebuildPolicyMode` | string | _(unset)_ | The environment tier of the rebuild policy: `NEVER`, `ALWAYS` or `THRESHOLD`, deciding when SchemaQuench rebuilds a table instead of altering it in place. A product, template or table that declares its own policy replaces it whole. With no policy declared anywhere, tables are altered in place. See [RebuildPolicy](configuration.md#rebuildpolicy). |
| `RebuildPolicyThreshold` | int | _(unset)_ | With `THRESHOLD`, the number of pending column modifications that triggers a rebuild. |
| `RebuildPolicyOnOrderMismatch` | bool | _(unset)_ | `true` also rebuilds a table whose deployed column order has drifted from the package. Composes with any mode. On MySQL and MariaDB under `OnlineApply` `Prefer` or `Require`, a table rebuilt only for its column order has its columns moved into order in place instead. See [OnlineApply](configuration.md#onlineapply). |
| `SystemVersioningAlterHistory` | string | _(unset)_ | **MariaDB only.** `KEEP` lets a column change on a system-versioned table proceed, and rewrites the stored history to match. Unset, MariaDB refuses the change. See [SystemVersioningAlterHistory](configuration.md#systemversioningalterhistory). |
| `DeliverData` | bool | `true` | Run the per-table `DataDelivery` step and the `TableData`-slot scripts. Set to `false` to ship a structure-only deployment that leaves reference data untouched -- pairs naturally with `UpdateTables: true` for "deploy schema, skip data" pipelines. |
| `RunScriptsTwice` | bool | `false` | Run object scripts twice to verify idempotency. A CI/testing tool. |
| `Target:SkipUnchangedObjects` | bool | `true` | Do not re-run an object script whose text is unchanged since it last applied and whose object the server still renders as it was left. A hand change on the server, an edited script, an `[ALWAYS]` name or a `-- SchemaSmith: AlwaysRun` comment runs it again. The key lives under `Target`; a top-level `SkipUnchangedObjects` is not read. See [Unchanged Object Scripts](#unchanged-object-scripts). |
| `Target:UnsupportedFeaturePolicy` | string | `warn` | What to do when the package declares a feature the detected target version cannot support. `warn` emits the object without the unsupported aspect and records it in the deployment summary; `fail` aborts the run with a message naming the feature and the version it requires. See [Version-adaptive code generation](#version-adaptive-code-generation). |
| `Target:CompatEncoding` | string | `auto` | **SQL Server only.** `auto`, `legacy` (XML) or `modern` (JSON): how SchemaSmith hands its own parsed schema model to SQL Server. `auto` picks from the detected compatibility level and server version; the override is a diagnostic escape hatch, not a tuning knob. See [Forcing the encoding](#forcing-the-encoding). |
| `Target:DestructiveChangePolicy` | string | `warn` | What a deploy does about dropping a table or column the package no longer declares: `allow`, `warn` (log and summary), or `fail` (refuse the step before anything in it is dropped). An unknown value stops the run. See [DestructiveChangePolicy](configuration.md#destructivechangepolicy). |
| `Target:AcceptDestructive` | string | `""` | The destructive changes that are intended, as `schema.table` or `schema.table.column`, separated by `;`; they go ahead under `fail`. Set per run, not in the package. |
| `Target:LockTimeoutSeconds` | int | _(engine default)_ | How long one statement waits for a lock another session holds (1--86400). Set on every connection the deploy opens. Unset, a deploy waits as the engine does: on SQL Server and PostgreSQL, forever. See [Timeouts and contention](configuration.md#timeouts-and-contention). |
| `Target:ContentionRetryAttempts` | int | `20` | How many times a statement that timed out waiting for a lock, or lost a deadlock, is run (1--100). SchemaSmith's own steps and the kindle only; scripts and data delivery are never retried. |
| `Target:CommandTimeoutSeconds` | int | `0` | How long one command may run; `0` is no limit. A command stopped by it is not retried. |
| `TrackRunOnceMigrations` | bool | `true` | Track run-once migration scripts. When `false`, all scripts run on every deployment. |
| `PruneObsoleteMigrationTracking` | bool | `true` | Remove tracking entries for scripts no longer in the package. When `Target` filters are active, prune is restricted to the targeted scope. See [PruneObsoleteMigrationTracking](#pruneobsoletemigrationtracking). |
| `CheckpointDirectory` | string | `""` | Directory for checkpoint files used by `--ResumeQuench`. When blank, defaults to a per-platform temp location. See [Checkpoint and Resume](#checkpoint-and-resume). |
| `MaxThreads` | int | `10` | Maximum parallel work units. Covers both database-level and schema-level iterations. Range 1--20; a value outside it, or one that is not a whole number, falls back to `10`. See [MaxThreads](#maxthreads). |
| `ScriptTokens` | object | `{}` | Config-level overrides for product script tokens. |

### Drop Control Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `PreventDrop` | bool | `false` | Environment-wide no-drop protection: when `true`, the drop-by-absence passes listed under [PreventDrop](#preventdrop) are suppressed for the run, and it completes normally, itemizing the withheld table, column, foreign-key, constraint, statistic, index and (MariaDB) application-time period drops in the deployment summary's `preventDrop` manifest. Transient drop-then-recreate for a declared change is unaffected. See [PreventDrop](#preventdrop). |
| `DropTablesRemovedFromProduct` | bool | `true` | Drop tables that exist in the database but aren't defined in the schema package. Also settable as a `Product.json` property — see [DropTablesRemovedFromProduct](#droptablesremovedfromproduct). |
| `DropColumnsRemovedFromProduct` | bool | `true` | Drop columns that exist in the database but aren't defined in the schema package. Resolves across a four-tier cascade (env → product → template → table) with explicit-false-sticky semantics. See [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | `true` | Drop foreign keys that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropForeignKeysRemovedFromProduct](#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | `true` | Drop table-level CHECK constraints that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropCheckConstraintsRemovedFromProduct](#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | `true` | **PostgreSQL only.** Drop EXCLUDE constraints that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropExcludeConstraintsRemovedFromProduct](#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | `true` | **SQL Server and PostgreSQL.** Drop user-created statistics objects that exist in the database but no longer appear in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropStatisticsRemovedFromProduct](#dropstatisticsremovedfromproduct). |
| `DropIndexesRemovedFromProduct` | bool | `true` | Drop a product-owned index (one SchemaSmith created and tracks) that no longer appears in the table JSON. Four-tier cascade, explicit-false-sticky. See [DropIndexesRemovedFromProduct](#dropindexesremovedfromproduct). |
| `DropUnknownIndexes` | bool | `false` | Drop indexes on managed tables that aren't defined in the schema package -- out-of-band indexes SchemaSmith never created. Three-tier cascade (env → product → template), explicit-false-sticky. See [DropUnknownIndexes](configuration.md#dropunknownindexes). |
| `DropSchemaBoundDependents` | bool | `false` | **SQL Server only.** Drop a `SCHEMABINDING` view or function that is blocking a column change, so the change can be applied and the module recreated afterwards. Three-tier cascade (env → product → template), explicit-false-sticky. See [DropSchemaBoundDependents](configuration.md#dropschemabounddependents). |
| `DropPeriodsRemovedFromProduct` | bool | _(unset)_ | **MariaDB only.** `true` drops an application-time period that the package no longer declares. Unset, the period stays: this flag defaults off, unlike most of the family. A table's own `DropPeriodsRemovedFromProduct` overrides it. See [DropPeriodsRemovedFromProduct](configuration.md#dropperiodsremovedfromproduct). |
| `DropEventsRemovedFromProduct` | bool | `false` | **MySQL and MariaDB.** Drop a scheduled event that exists on the server but no longer appears in the package. Environment-level only: an event has no product, template or table tier. See [DropEventsRemovedFromProduct](configuration.md#dropeventsremovedfromproduct). |

### Logging and Diagnostics Settings

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `VerboseLogging` | bool | `false` | Include informational output from user scripts in the progress log: `PRINT` and low-severity messages on SQL Server, `RAISE NOTICE` on PostgreSQL. SchemaSmith's own progress messages always appear. SchemaQuench does not log informational messages from MySQL or MariaDB scripts, so the setting has no effect there. |
| `WriteDebugSql` | bool | `false` | Write the SQL of each step SchemaQuench runs to `.sql` files in `ArtifactPath`. The files hold real values, for local debugging only. The `--WriteDebugSql` switch turns it on for one run. See [Debug SQL output](#debug-sql-output). |
| `ArtifactPath` | string | _(unset)_ | Directory where `WriteDebugSql` writes the files. Unset, the current working directory; a relative path is resolved from it. The directory is created if it does not exist. See [ArtifactPath](configuration.md#artifactpath). |
| `FailureContextLines` | int | `25` | How many lines of lead-up context each failure captures in `SchemaQuench - Failures.log`. `0` disables context capture; the roll-up still lists the failed scopes and their errors. See [Failure triage roll-up](configuration.md#failure-triage-roll-up). |
| `BottleneckThresholdMs` | int | `30000` | The milliseconds an individual slot measurement must exceed to be listed as a bottleneck in the deployment summary. See [Tuning bottleneck detection](deployment-summary-report.md#tuning-bottleneck-detection). |
| `ExitNonZeroOnWarning` | bool | `false` | Exit `1` instead of `0` when the run finished but logged a warning, for pipelines that treat warnings as failures. Never lowers or replaces a failure code. The `--ExitNonZeroOnWarning` switch turns it on for one run. See [Exit Codes](#exit-codes). |
| `LogHygiene` | object | _(unset)_ | Tunes how sensitive values are kept out of the logs, with the `LogTokens`, `ScrubTokens`, `ScrubPatterns` and `AllowTokens` keys. Unset, the default scrubbing applies. See [Tuning the scrubbing](configuration.md#tuning-the-scrubbing). |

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
    "TemplateTargets": {},
    "SkipUnchangedObjects": true,
    "UnsupportedFeaturePolicy": "warn",
    "CompatEncoding": ""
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
  "LogHygiene": {
    "LogTokens": true
  }
}
```

`DropUnknownIndexes` and `DropSchemaBoundDependents` default to `false` but are shown as `""` on purpose. An explicit `false` at the environment tier is sticky: it locks the flag off for every product and template, so a product that turns it on is overruled. Leaving it unset lets them decide.

Settings that apply to one engine or a subset: `Target:IntegratedSecurity`, `Target:SecondaryServers`, `Target:CompatEncoding`, `OnlineApplyMaxDuration` and `DropSchemaBoundDependents` are SQL Server only; `Target:Schemas` and `DropStatisticsRemovedFromProduct` apply on SQL Server and PostgreSQL; `DropExcludeConstraintsRemovedFromProduct` is PostgreSQL only; `DropEventsRemovedFromProduct` applies on MySQL and MariaDB; `DropPeriodsRemovedFromProduct` and `SystemVersioningAlterHistory` are MariaDB only. `VerboseLogging` has no effect on MySQL or MariaDB.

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
| `Target:Databases` | string array | `[]` | Run only against these databases. Empty array means no filter -- all discovered databases run. |
| `Target:Schemas` | string array | `[]` | Run only against these schema names. Empty array means no filter -- all discovered schemas run. Applies only to schema-template iterations; regular-template work units bypass this filter entirely. |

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

Default: `10`. Range: `1`--`20`. A value outside that range, or one that does not parse as a whole number, is replaced by the default without a message, so `MaxThreads: 32` runs ten at a time, not twenty.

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
6. **Setup scripts** -- Executes scripts from any folder in the `Setup` slot, before any object or table is touched. Sequential, run on every deploy, and the first error stops the deploy. See [The Setup slot](#the-setup-slot).
7. **Objects, first pass** -- Executes the `Objects`-slot scripts whose text holds no `{{…}}` token (a script that needs a query token is held back), using the dependency retry loop. If `RunScriptsTwice` is enabled, runs a complete second pass to verify idempotency.
8. **Types and sequences** -- PostgreSQL deploys the template's declared domain types, enum types and sequences; SQL Server and MariaDB their sequences. Before the tables, because a column can be of a domain or enum type and a default can call `nextval()` or `NEXT VALUE FOR`. Checkpointed as `DomainTypeQuench`, `EnumTypeQuench` and `SequenceQuench`.
9. **Add tables and columns** -- Parses `Tables/*.json` into session working tables for every later table step, then, in this order: refuses the deploy if another product owns a declared table (see [Table Ownership](#table-ownership)); on SQL Server neutralizes or refuses what the detected version cannot support (`DegradeUnsupportedFeatures`) and refuses a CDC change the capture-instance limit would block (`CdcPreflight`); checks each expression SchemaSmith has not recorded on a scratch copy (`ExpressionMapAdopt`, see [Expression change detection](#expression-change-detection)); and runs `MissingTableAndColumnQuench`, which renames tables and columns by `OldName`, creates missing tables and adds missing columns. Never checkpointed -- a resumed run repeats it to rebuild the session working tables. Skipped when `UpdateTables` is `false` or the template is index-only.
10. **Objects, second pass** -- Retries the token-free `Objects`-slot scripts, now that missing tables exist, then resolves the template's query tokens into every slot's scripts.
11. **Before scripts** -- Executes migration scripts from any folder in the `Before` slot. Sequential and tracked.
12. **Database toggles check** (SQL Server, only when the template has Before scripts) -- Decides whether the database has the Change Data Capture and Change Tracking its tables ask for, after the Setup and Before scripts so either can enable them. Without Before scripts this check runs inside step 9, before any table is created, which is still after the Setup scripts.
13. **ModifiedTableQuench** -- Drops tables removed from the product (their inbound foreign keys and temporal history first), elects tables for a [rebuild](configuration.md#rebuildpolicy), drops modified or removed indexes, foreign keys, check constraints, statistics and (PostgreSQL) exclude constraints, alters existing columns, drops columns removed from the product, and converges table attributes (compression on SQL Server; engine, collation, comment, row format, encryption, compression, auto-increment seed and system versioning on MySQL and MariaDB). On SQL Server it also converges a ledger table's generated columns and view name (SQL Server 2022) and stamps table ownership; on SQL Server and PostgreSQL the views and routines it had to drop for a column change are queued for the after-tables object pass. See [Column Changes](#column-changes). Checkpointed as `ModifiedTables`.
14. **Vector index rebuild** (MariaDB 11.7 and later) -- Drops a `VECTOR` index whose `M` or `Distance` changed, for step 17 to build again as declared.
15. **AfterTablesObjects pass** -- Executes `AfterTablesObjects`-slot scripts (triggers, DDL triggers, rules, post-table views, schema-bound modules) using the dependency retry loop, together with any `Objects`-slot script not yet applied -- including the ones steps 7 and 10 held back for a query token, whose values step 10 has since resolved.
16. **BetweenTablesAndKeys** -- Executes migration scripts from any folder in the `BetweenTablesAndKeys` slot. Sequential and tracked.
17. **MissingIndexesAndConstraintsQuench** -- Adds computed and generated columns, (SQL Server) period columns and system versioning for temporal tables, missing indexes, statistics, defaults, check constraints and full-text indexes, and (PostgreSQL) exclude constraints and row-level security policies. On PostgreSQL the same step then applies declared descriptions (`DescriptionQuench`), replica identity (`ReplicaIdentityQuench`) and records table and index ownership. An index-only template runs `IndexOnlyQuench` here instead. On PostgreSQL the index and constraint work queued for [OnlineApply](configuration.md#onlineapply) runs after the procedure returns. Checkpointed as `IndexesAndConstraints`.
18. **Table features** (SQL Server) -- Converges declared index `Disabled` state (`IndexStateQuench`), FILESTREAM columns, Change Data Capture (`CdcQuench`, including a capture-instance rotation step 13 decided on) and Change Tracking, in that order, because each needs what the one before it created. Checkpointed as `TableFeatures`.
19. **Record expressions** -- Records what each expression-bearing object was applied with, so the next deploy compares against it. A failure here is logged and does not fail the deploy.
20. **AfterTablesScripts** -- Executes migration scripts from any folder in the `AfterTablesScripts` slot. Sequential and tracked.
21. **Final object pass** -- Runs the `Objects`- and `AfterTablesObjects`-slot scripts not yet applied, with the final attempt's failures reported as errors.
22. **Table data delivery** -- Merges table data described by per-table `DataDelivery` blocks, ordered by foreign key dependencies. See [Table Data Delivery](#table-data-delivery). Then executes any hand-written scripts in the `TableData` slot using the dependency retry loop. Skipped when `DeliverData` is `false`. Checkpointed as `TableDataDelivery`.
23. **ForeignKeyQuench** -- Creates, drops and modifies foreign keys to match the schema package; after the data, so delivered rows satisfy them. In the same step: constraint enforcement and validation state (`ConstraintStateQuench`, SQL Server and PostgreSQL), and on SQL Server edge constraints (`EdgeConstraintQuench`, SQL Server 2019 and later) and the declared extended properties and descriptions of tables, columns, indexes, foreign keys and check constraints (`ExtendedPropertyQuench`). Checkpointed as `ForeignKeys`.
24. **Materialized views** (PostgreSQL), **scheduled events** (MySQL, MariaDB), **indexed views** (SQL Server) -- Deployed through the platform's procedure when the template declares any; an indexed view's carried permissions are put back here. Checkpointed as `MaterializedViewQuench`, `EventQuench` and `IndexedViewQuench`.
25. **Re-apply permissions** -- Puts back the grants captured off any module a script dropped and re-created. See [Preserved Permissions](#preserved-permissions).
26. **After scripts** -- Executes migration scripts from any folder in the `After` slot. Sequential and tracked.
27. **Stamp version** -- Executes `Template.VersionStampScript` if configured. Checkpointed as `VersionStamp`.

As the work unit ends, SchemaQuench reads and clears the change-audit rows its procedures wrote for the deployment summary, and on MySQL and MariaDB drops the session working tables.

When `UpdateTables` is `false`, the table steps -- 9, 12, 13, 14, 17, 18, 19 and 23 -- are skipped; scripts, data delivery and step 24 still run. When `IndexOnlyTableQuenches` is enabled on a template, steps 9, 12, 13, 18 and 23 are skipped and step 17 runs the platform's `IndexOnlyQuench` procedure instead, so the template manages only the indexes of tables it does not own.

---

## Engine Version Compatibility

Each schema package targets a single engine, declared by `Platform` in its `Product.json`, and SchemaQuench adapts the DDL it generates to the version of that engine on each target rather than demanding uniformity. The minimum supported version for every engine is listed in the table below. When you need to enforce a version floor, declare it once in `Product.json`.

### Supported engine range

These are the minimum versions SchemaSmith supports for deployment:

| Platform | Minimum supported |
|----------|------------------|
| SQL Server | 2008 (major version 10) |
| PostgreSQL | 12 |
| MySQL | 5.7.16 on the 5.7 line; 8.0.11 on the 8.0 line |
| MariaDB | 10.2.13 |

**MySQL's floor is a patch, on two lines:** each line's oldest GA that can still be run. That is 5.7.16 on the 5.7 line (older 5.7 images no longer load) and 8.0.11 on the 8.0 line (its first GA). 5.7.0-5.7.15 and 8.0.0-8.0.10 are refused before anything runs, naming the detected version. Within the 8.0 line, features that arrived in a later patch (functional indexes and expression defaults in 8.0.13, enforced CHECK constraints in 8.0.16, multi-valued indexes in 8.0.17, invisible columns in 8.0.23) are each gated on their own patch and degrade through the unsupported-feature policy below it. MariaDB's floor is a patch too: 10.2.13. The `JSON` type SchemaSmith's helpers declare arrived in 10.2.7, but 10.2.7 and 10.2.8 return NULL from every JSON function that builds a string holding a backtick, and every extracted name holds one; table data delivery arrives altered on 10.2.9 and 10.2.10, and runs the server out of memory on 10.2.11 and 10.2.12.

**And the other end of the range is measured, not assumed — new in v2.7.0.** Every engine also has a
CI leg pinned to that engine's **`latest`** tag, so each release is exercised against whatever the vendor
currently ships, alongside the floor and the long-term-support versions in between. A deliberate ratchet
sits behind it: when an engine publishes a new major, that leg's build **fails** rather than quietly
rolling forward, because a floating leg rotates coverage instead of accumulating it — the version it used
to test stops being tested the moment it moves. Clearing that failure is a decision (pin the outgoing
version as a permanent leg, or knowingly accept the hole), which is what keeps "through current" from
decaying into "current as of whenever someone last looked".

> **What "verified against current" does and does not promise.** It means the full suite runs green on
> that engine — SchemaSmith's SQL parses, deploys and compares correctly there. It does **not** mean every
> feature a newer version introduced is modelled: a data type or DDL form SchemaSmith does not know about
> is carried through as an opaque type string or simply not offered, rather than supported natively. If
> you depend on something a recent release added, check the [Engine Version
> Compatibility](#engine-version-compatibility) matrix below for whether it is declared.

**These floors are enforced automatically — you don't declare anything.** Before any deployment (SchemaQuench) or extraction (SchemaTongs) work begins, the target server's version is detected and logged; a below-floor server aborts the run with a clear "unsupported version" message instead of failing later with a raw engine error. For SQL Server, the target database's `compatibility_level` is checked too — it must be `100` or higher (SQL Server 2008); a database below that is reported distinctly from a too-old server. Between compatibility levels 100 and 120 SchemaSmith ingests its schema model as XML rather than JSON (`OPENJSON`'s JSON path is a parse error below 130) — automatically, see [Version-adaptive code generation](#version-adaptive-code-generation) below. `MinimumVersion` (below) is a separate, opt-in gate for raising the floor *further* per product.

**MySQL 5.7 / MariaDB 10.2 — what adapts at the floor.** The schema model parses on both (a version-agnostic `JSON_EXTRACT` shred replaces `JSON_TABLE`, which is MySQL 8.0 / MariaDB 10.6), and column/index renames that need newer DDL fall back to an equivalent path automatically (a below-`RENAME COLUMN`/`RENAME INDEX` target gets `CHANGE COLUMN` / drop-and-recreate — same end state). A few features have no equivalent below their introduction and degrade through the unsupported-feature policy (`Target:UnsupportedFeaturePolicy`, default `warn` → apply without the feature + a downgrade-manifest line; `fail` → abort): **CHECK constraints** require MySQL **8.0.16** or MariaDB **10.2.22**; **descending index key parts** are stored ascending below MySQL 8.0 / MariaDB 10.8; and **automatic table-data delivery** requires MySQL **8.0** (on MariaDB 10.2 it works via a recursive-CTE shred — full support; below the MySQL floor, use manual data scripts). **The hard wall is the floor itself, and it is not really about JSON.** MySQL **5.6** and MariaDB **10.1** are rejected outright because they have no way to expand a payload into ROWS: no JSON functions (MySQL 5.7 / MariaDB 10.2), no recursive CTE (MySQL 8.0 / MariaDB 10.2), and no set-returning XML shredder at any version. They do have XML — `ExtractValue()` and `UpdateXML()` — but those are *scalar*: one XPath, one string. That is the difference from SQL Server, where the fallback below the JSON cliff works because the `xml` type carries `.nodes()`, which returns a rowset. There is no MySQL-family equivalent to fall back to, which is also why MariaDB 10.2 is the first version that can deliver data at all — it is where recursive CTEs arrive.

### MinimumVersion pre-flight gate

You can raise the floor for a specific product by declaring `MinimumVersion` in `Product.json`. Before any deployment work begins, SchemaQuench detects the version of every resolved target. If any target is below the declared floor, the entire run aborts with a manifest naming each below-floor server and its detected version. Nothing is deployed -- no partial work, no side effects on any target.

See [Schema Packages -- Product.json](schema-packages.md#productjson) for the accepted value formats (`16` or `2022` for SQL Server; `15` for PostgreSQL; `8.0` for MySQL; `10.6` for MariaDB) and configuration details. The declared value may be any supported version — for example `5.7.16` (MySQL) or `10.2.13` (MariaDB) to pin exactly at the floor. On MySQL and MariaDB a value with a patch is compared patch for patch, so `8.0.30` refuses an 8.0.22 server; a value with a pre-release suffix, such as PostgreSQL `18beta1`, reads as its leading number.

If a target's version cannot be determined, that is a hard error -- SchemaQuench never deploys blind against an unknown version. An unparseable `MinimumVersion` value fails at startup before any connections open.

#### The detected version is reported in each engine's own form

Pre-flight logs the version it detected for every server, and -- **with one exception** -- that string is whatever the engine itself publishes; SchemaSmith does not reshape the four into a common format. They look quite different, and that is deliberate rather than an inconsistency to work around:

| Platform | Detected version reads like | Why that precision |
|----------|-----------------------------|--------------------|
| SQL Server | `16.0.4260.1` (full build) | Servicing level is load-bearing: `CREATE OR ALTER` arrived in 2016 **SP1**, so `13.0.4001` and `13.0.1601` are the same major and behave differently. |
| PostgreSQL | `16` (major) | PostgreSQL gates features on the major; the minor carries no capability difference to report. The server reports `server_version_num` as a packed integer (`160013`); SchemaSmith normalizes it to the major for display. It is the one engine whose logged version is not the raw string the server published. |
| MySQL | `8.0.45` | Feature boundaries land mid-major -- CHECK constraints at **8.0.16**, so a major alone cannot answer the question. |
| MariaDB | `11.4.12-MariaDB-ubu2404` | Same reason, plus the vendor/build tail the server appends -- `RENAME COLUMN` at **10.5.2**, native `UUID` at **10.7**. |

Normalizing all four to a bare major would read tidier and tell you less: on three of the four engines it would discard the digits SchemaSmith's own version gates turn on, and a degrade you needed to diagnose would become invisible in the log. **The comparison is unaffected either way** -- the floor check and `MinimumVersion` both parse each engine's form correctly, so a passing or failing verdict never depends on how the string is printed.

What you *declare* is a separate, friendlier grammar: `MinimumVersion` takes `16` or `2022` on SQL Server, `15` on PostgreSQL, `8.0` or `8.0.30` on MySQL, `10.6` or `10.6.4` on MariaDB. You never have to match the detected string's shape -- declare the floor you need and SchemaSmith compares it correctly against whatever the server reports.

### Version-adaptive code generation

When the supported range across your targets diverges, SchemaSmith adapts the DDL it generates automatically. There is nothing to configure -- you deploy the same package to older and newer engine versions and SchemaSmith picks the right form for each target.

#### PostgreSQL



The following cases apply only to PostgreSQL, whose supported range (12 through current) spans versions that differ in available DDL.

A feature a target version lacks is either taken by an equivalent longer path (same end state), or -- where there is no equivalent -- degraded through the **unsupported-feature policy** (`Target:UnsupportedFeaturePolicy`, default `warn`): the object is emitted without the unsupported aspect and each affected object is listed under **Unsupported Feature Downgrades** in the deployment summary, so you know exactly what was relaxed. Set `Target:UnsupportedFeaturePolicy=fail` (for example `SmithySettings_Target__UnsupportedFeaturePolicy=fail`) to abort instead with a "requires PostgreSQL N" message rather than deploy a silently-degraded schema.

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **`NULLS NOT DISTINCT`** (unique index / constraint) | PostgreSQL 15 | emits the object *without* the clause + records a downgrade |
| **Unlogged sequence** (`"PersistenceType": "Unlogged"`) | PostgreSQL 15 | creates the sequence logged and leaves an existing one's persistence alone + records a downgrade |
| **`MERGE` data delivery** (`Insert/Update`) | PostgreSQL 15 | uses a manual, NULL-safe INSERT + UPDATE upsert with identical semantics |
| **In-place generated-column expression change** (`SET EXPRESSION`) | PostgreSQL 17 | drops and re-adds the generated column (data type, collation, nullability, storage, compression preserved) |
| **Per-column compression** (`SET COMPRESSION`) | PostgreSQL 14 | omits the compression + records a downgrade |
| **Statistics target** (`StatisticsTarget` on an extended-statistics object) | PostgreSQL 13 | creates the object without a target + records a downgrade |
| **Expression statistics** (`CREATE STATISTICS` on an expression) | PostgreSQL 14 | skips the statistic + records a downgrade |
| **Removing a column's generation** (`DROP EXPRESSION`) | PostgreSQL 13 | drops and re-adds the column as a plain column + records a downgrade (the previously-computed values are not preserved, unlike the in-place conversion available on 13+). Under `fail` the deploy is refused before anything is dropped |
| **Table access method** (changing it on an existing table, `SET ACCESS METHOD`) | PostgreSQL 15 | leaves the table on its current access method + records a downgrade. A new table gets its declared method on every supported version (`CREATE TABLE ... USING`, PostgreSQL 12) |
| **Table access method on a partitioned table** (`AccessMethod` with `Partitioning`) | PostgreSQL 17 | creates the partitioned table without one, so its partitions take the database's default + records a downgrade |
| **`VIRTUAL` generated columns** | PostgreSQL 18 | skips the column + records a downgrade (`STORED` is unaffected — it has been available since 12) |
| **`NOT ENFORCED` constraints** (a check constraint or foreign key with `Enforced: false`) | PostgreSQL 18 | creates the constraint enforced + records a downgrade; `Validated: false` (`NOT VALID`) is available since 12 |
| **`WITHOUT OVERLAPS`** (a primary key or unique constraint with `WithoutOverlaps: true`, a temporal key) | PostgreSQL 18 | creates the key without the clause + records a downgrade; on 18 the key needs the `btree_gist` extension when a key column is scalar |
| **Online foreign key on a partitioned table** (`OnlineApply` `Prefer`) | PostgreSQL 18 | adds the key with the plain statement, which checks the rows while it holds its locks, and records `unavailable` as its mode; under `Require` the deploy is refused, naming the key |
| **`ON DELETE SET NULL (columns)`** (a foreign key with `SetNullColumns`, also `SET DEFAULT`) | PostgreSQL 15 | creates the key with the plain action, which sets every key column + records a downgrade |

The version-sensitive system-catalog reads SchemaSmith uses to compare and extract state (per-column compression, expression statistics, `NULLS NOT DISTINCT`, INCLUDE columns) are branched automatically so they parse on the older server too — extraction and idempotency work the same on 12 as on current PostgreSQL. Delete-on-absence data delivery uses a single `MERGE … WHEN NOT MATCHED BY SOURCE THEN DELETE` on 17+ and a `MERGE` + follow-on `DELETE … WHERE NOT EXISTS` (keyed identically, same merge filter) on 15/16; below 15 it is the same version-agnostic `DELETE`. In every case the end state is identical — deploy the same package to PostgreSQL 12 through current and you get the same database, minus only the features the target genuinely cannot support (which the deployment summary names).

#### SQL Server



Two independent adaptations, both automatic. Below **compatibility level** 130 (SQL Server 2016) SchemaSmith switches its entire model-ingest and compare encoding from JSON to XML. Separately, features introduced after the target's **server version** are degraded through the unsupported-feature policy, exactly as on the other engines.

**Adaptation 1 — the encoding switch (compatibility-level gated).** This one is not a degrade; nothing is lost. SchemaSmith hands its parsed schema model to the server as JSON (`OPENJSON` / `FOR JSON`) at compatibility level 130 and above, and as XML (`.nodes()` / `.value()` / `FOR XML PATH`) below 130 — because `OPENJSON`'s JSON path is a parse error under compatibility level 130. The switch is chosen from the detected compatibility level and server version, and applies to deployment (SchemaQuench) and extraction (SchemaTongs) alike, reaching down to compatibility level 100 (SQL Server 2008). Constructs SchemaSmith itself uses — `STRING_AGG … WITHIN GROUP` and `STRING_SPLIT` — fall back to `FOR XML PATH` ordered aggregation and a split function on the XML path, so the end state is identical to a modern deployment. **These two are gated differently, and only one gate is the compatibility level.** `STRING_SPLIT` requires compatibility level 130. `STRING_AGG` requires **SQL Server 2017** (server major 14) and is not compatibility-level gated at all — it parses at every level down to 100 on a server that has it. The distinction matters because a SQL Server 2016 server reports compatibility level 130 while having no `STRING_AGG` whatsoever, so the fallback is chosen from the detected server version, not the compatibility level alone. (`STRING_AGG`'s optional `WITHIN GROUP (ORDER BY …)` clause additionally requires compatibility level 110.)

##### Forcing the encoding

`auto` is the default and picks correctly from the detected compatibility level and server version. The override is a diagnostic escape hatch, not a tuning knob: **there is no schema you can express on one encoding and not the other, and no performance or feature difference to buy.** The resulting database is identical either way.

| Setting | Read by | Values |
|---|---|---|
| `Target:CompatEncoding` | SchemaQuench (deployment) | `auto` (default), `legacy` (XML), `modern` (JSON) |
| `Source:CompatEncoding` | SchemaTongs (extraction) | same three |

For example `SmithySettings_Target__CompatEncoding=legacy`. DataTongs honours `Source:CompatEncoding` too, for the queries it builds a delivery script from. Any other value forces nothing: the encoding is chosen as for `auto`, and SchemaQuench warns that the value is ignored.

> **Don't confuse this with `DeliveryEncoding`.** Two settings, both with "encoding" in the name, and they control unrelated things. **`CompatEncoding`** (this one) is how SchemaSmith talks to SQL Server about *its own schema model* — invisible in your package and in the resulting database. **[`ShouldCast:DeliveryEncoding`](datatongs.md#delivery-encoding-xml-for-legacy-sql-server)** is a DataTongs feature that decides the format of the *data content files it writes* — `Json` or `Xml` — which is what you want when porting data to another platform or handing it to an external vendor. Changing one tells you nothing about the other.

**What it actually changes.** The encoding is how SchemaSmith hands its own parsed model to SQL Server and reads it back — internal plumbing between the tool and the server, not anything about your package, your DDL, or the database that results. Concretely it selects which helper procedures are installed: on `legacy`, five are replaced by XML twins (`BootstrapTableQuench`, `IndexOnlyQuench`, `IndexedViewQuench`, `GenerateTableJson`, `GenerateIndexedViewJson`) and the JSON-only `fn_FormatJson` is not installed at all. The setting is part of the kindle stamp, so changing it re-installs the matching helper set on the next run.

**Where you'd see it.** SchemaQuench logs the encoding it resolved for each database during pre-flight; SchemaTongs names it per object as it extracts — `Cast Json for dbo.Customer` / `Cast Xml for dbo.Customer`.

**When it is genuinely useful.** Reproducing a legacy-path problem on hardware you actually have: set `legacy` against a modern server and SchemaSmith takes exactly the code path a SQL Server 2008–2016 target would, with no old server to maintain. That is the case it exists for.

> **`modern` cannot rescue an old target.** Forcing JSON onto a database below compatibility level 130, or a server below 2017, enables nothing — `OPENJSON`'s JSON path is a parse error there and `STRING_AGG` does not exist, so the run fails during kindling rather than degrading. `auto` already chooses JSON wherever JSON works, so there is no target where `modern` succeeds and `auto` would not have picked it anyway.

**What `legacy` costs you.** One thing, and only on extraction: the open-ended custom-property `Extensions` bag is dropped when SchemaTongs reverse-engineers a table on the XML encoding (the callout below). The typed model — columns, indexes, keys, constraints, statistics — round-trips intact.

> **Legacy fallback (SQL Server only):** On the XML (legacy) encoding, the open-ended custom-property `Extensions` bag is dropped when SchemaTongs reverse-engineers a table below the JSON cliff. The typed schema model — columns, indexes, keys, constraints, statistics — round-trips intact; only the free-form `Extensions` metadata is not carried on the legacy encoding.

**Adaptation 2 — feature degrades (server-version gated).** The same **unsupported-feature policy** the other engines use (`Target:UnsupportedFeaturePolicy`, default `warn`): a feature the target's server version predates is applied without the unsupported aspect and each affected object is listed under **Unsupported Feature Downgrades** in the deployment summary. Set `Target:UnsupportedFeaturePolicy=fail` to abort instead, naming the required version. These gate on the **server version**, not the compatibility level — a modern server hosting a database left at an old compatibility level still supports all of them.

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **Temporal tables** (`IsTemporal`, `SYSTEM_VERSIONING`) | SQL Server 2016 | creates the table *without* system-versioning + records a downgrade |
| **Dynamic data masking** (`MASKED WITH`) | SQL Server 2016 | creates the column *unmasked* + records a downgrade |
| **Always Encrypted** (`ENCRYPTED WITH`) | SQL Server 2016 | creates the column *unencrypted* + records a downgrade |
| **Nonclustered columnstore index** | SQL Server 2012 | skips the index + records a downgrade |
| **Declared SQL Server sequence** (`Sequences/*.json`) | SQL Server 2012 | skips the sequence + records a downgrade |
| **Clustered columnstore index** | SQL Server 2014 | skips the index + records a downgrade |
| **Writable nonclustered columnstore** | SQL Server 2016 | skips the index + records a downgrade. On 2012 and 2014 a nonclustered columnstore index makes its table read-only, so creating it would change what the application can do. An index already on the table is left in place |
| **Clustered columnstore beside rowstore indexes** | SQL Server 2016 | skips the columnstore index and keeps the rowstore indexes, which carry keys and uniqueness + records a downgrade. SQL Server 2014 refuses the combination. An index already on the table is left in place |
| **Clustered columnstore over a `(max)` or computed column** (a new clustered columnstore index on a table with a `(max)` or non-persisted computed column) | SQL Server 2017 | skips the index + records a downgrade; the engine refuses it below 2017 |
| **Ordered clustered columnstore** (`Order` on a clustered columnstore index) | SQL Server 2022 | creates the index unordered + records a downgrade |
| **Ordered nonclustered columnstore** (`Order` on a nonclustered columnstore index) | SQL Server 2025 | creates the index unordered + records a downgrade |
| **Spatial index AUTO_GRID tessellation** (`GEOMETRY_AUTO_GRID`, `GEOGRAPHY_AUTO_GRID`) | SQL Server 2012 | creates the index with the `GRID` scheme of the same family, and that scheme's defaults for anything not declared + records a downgrade. A redeploy leaves it as it is |
| **Spatial index compression** (`SpatialIndexes` `CompressionType` `ROW` or `PAGE`) | SQL Server 2012 | creates the index uncompressed + records a downgrade; 2008 R2 has no `DATA_COMPRESSION` on a spatial index on any edition. A redeploy leaves it as it is |
| **Memory-optimized constraints** (a foreign key, `CHECK`, `UNIQUE` index or constraint, or `(max)` column on a `MemoryOptimized` table) | SQL Server 2016 | refuses the deploy before any change, naming each table and what it declares: 2014's In-Memory OLTP has none of them and cannot alter the table to add them later. (2014 hosts memory-optimized tables only on Enterprise, Developer and Evaluation editions.) |
| **Memory-optimized computed columns** | SQL Server 2017 | refuses the deploy before any change, naming each table, for the same reason |
| **Online index build** (`OnlineApply` `Prefer`) | SQL Server 2012, Enterprise, Developer or Evaluation edition, Azure SQL Database or Managed Instance | builds the index with the plain statement and records `unavailable` as its mode; Standard, Web and Express have no online build at any version. Under `Require` the deploy is refused, naming the index |
| **Online column change** (`OnlineApply` `Prefer`) | SQL Server 2016, Enterprise, Developer or Evaluation edition, Azure SQL Database or Managed Instance | changes the column with the plain `ALTER COLUMN` and records `unavailable` as its mode. Under `Require` the deploy is refused, naming the column |
| **Resumable index build** (`OnlineApplyMaxDuration`) | SQL Server 2019 | builds the index online without `RESUMABLE` |
| **Selective XML index** (`Selective`, `ForPath`) | SQL Server 2012 SP1 | skips the selective XML index and every secondary on it, so the table deploys without them + records a downgrade. On SQL Server 2012 the feature is also off in each database until `sys.sp_db_selective_xml_index` turns it on, and it is skipped the same way until then |
| **JSON index** (`JsonIndexes`) | SQL Server 2025 | skips the JSON index, so the table deploys without it + records a downgrade. A JSON index needs a `json` column, which is 2025 too, so this is reached only by a package that declares one on another type |
| **Graph tables** (`NODE` / `EDGE`) | SQL Server 2017 | creates the table with all its declared columns, *without* graph semantics + records a downgrade |
| **Edge constraints** (`EdgeConstraints` on an edge table) | SQL Server 2019 | creates the edge table without the constraint + records a downgrade |
| **Ledger tables** | SQL Server 2022 | creates an ordinary table + records a downgrade. The direction is deliberate: a ledger table cannot be converted or dropped afterwards, so not creating one is far easier to recover from than creating one by accident |
| **Database-scoped configuration setting** (`ScopedConfiguration` in `DatabaseSettings.json`) | SQL Server 2016 | reads nothing and reports the setting as one that cannot be fixed on this server, at its `OnDrift` level |
| **XML compression** | SQL Server 2022 | creates the table, index or XML index without the compression clause + records a downgrade. Nothing an application can observe changes — only the storage saving is lost |

> **Check the manifest before deploying to a pre-2016 target.** Under the default `warn`, a masked column is created unmasked and an Always Encrypted column is created unencrypted — the deploy completes and the downgrade is recorded (the run exits `1`, outcome `Incomplete`), but the protection is not there. If a silently-unprotected column is worse for you than a failed deployment, set `Target:UnsupportedFeaturePolicy=fail`.

One further case is compatibility-level gated rather than version gated: a `Json`-encoded [data delivery](schema-packages.md#content-encoding) aimed at a below-130 SQL Server target is not degraded at all. SchemaQuench converts the content to the XML shape as it reads it and delivers it through the XML merge, which works at every compatibility level, so nothing is skipped and the package needs no change.

**Two are gated on the server's *edition*.** Before SQL Server 2016 SP1, **Data compression** (`CompressionType` `ROW` or `PAGE`) and **columnstore indexes** need Enterprise or Developer edition; Standard, Web and Express refuse them. There, the table or index is created uncompressed and a columnstore index is skipped, each with a downgrade recorded. From 2016 SP1 every edition has both.

**Full-text statistical semantics** (`STATISTICAL_SEMANTICS` on a full-text column) needs a semantic language statistics database registered on the server; without one, SQL Server refuses the whole full-text index. The index is created without semantic statistics and a downgrade is recorded.

**Full-text indexes without Full-Text Search** fail on a server that has no Full-Text Search installed, which includes the stock SQL Server Linux container images until the `mssql-server-fts` package is added. The table deploys without its full-text index and a downgrade is recorded; under `fail` the deploy is refused before any change, naming each table. A later deploy to a server that has it creates the index.

**Three more route through the same policy but are gated on server *state*, not version** — every supported version can do them, if the feature is turned on. **Change Data Capture** and **Change Tracking** need the feature enabled on the database; **FILESTREAM** columns need FILESTREAM enabled on the server *and* a FILESTREAM filegroup on the database. Where the prerequisite is absent, the object is deployed without that aspect and a downgrade is recorded, exactly as a version degrade would be — so a package that assumes CDC is on does not fail, it quietly deploys without it under the default `warn`. Enable the prerequisite, or set `Target:UnsupportedFeaturePolicy=fail`, if that is not what you want.

#### MySQL / MariaDB



The supported range (MySQL 5.7.16 and 8.0.11 through current, MariaDB 10.2.13 through current) spans versions that differ in available DDL and JSON support, so the same package adapts per target.

The schema model itself parses on every supported version — a version-agnostic `JSON_EXTRACT` shred stands in for `JSON_TABLE` (MySQL 8.0 / MariaDB 10.6), so nothing about kindling or ingest depends on the target version. Beyond that, a feature a target lacks is either taken by an equivalent path (same end state) or degraded through the **unsupported-feature policy** (`Target:UnsupportedFeaturePolicy`, default `warn` → emit without the feature + an **Unsupported Feature Downgrades** line; `fail` → abort with a "requires MySQL N" message):

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **Column rename** (`RENAME COLUMN`) | MySQL 8.0 / MariaDB 10.5.2 | reproduces the rename with `CHANGE COLUMN`, reconstructing the current column definition (same end state) |
| **Index rename** (`RENAME INDEX`) | MariaDB 10.5.2 (MySQL 5.7 has it) | drops and recreates the index under the new name from its live definition (same end state) |
| **Instant column add or drop** (`OnlineApply` `Prefer` or `Require`) | MySQL 8.0.29 / MariaDB 10.4 | adds or drops the column with `ALGORITHM=INPLACE, LOCK=NONE` instead, which rebuilds the table without blocking writes, and records `online` as its mode. MySQL 8.0.12–8.0.28 and MariaDB 10.3 add instantly only at the end of the table; MySQL 5.7 and MariaDB 10.2 have no `INSTANT` |
| **Online table copy** (`OnlineApply` `Prefer`, `ALGORITHM=COPY, LOCK=NONE`) | MariaDB 11.2 (MySQL: no equivalent at any version) | a change `INPLACE` cannot take, such as a column type change, runs as written, blocking writes while it copies, and records `unavailable` as its mode; under `Require` the deploy is refused, naming the statement |
| **CHECK constraints** | MySQL 8.0.16 / MariaDB 10.2.22 | emits the table *without* the check + records a downgrade (MySQL before 8.0.16 parses and ignores CHECK, so it can neither be created nor detected; MariaDB before 10.2.22 has no `INFORMATION_SCHEMA.CHECK_CONSTRAINTS`, so a deployed check cannot be read back). On MariaDB a column's own `CheckExpression` is skipped and recorded the same way. A check's `Enforced: false` (`NOT ENFORCED`, MySQL only) rides the same gate. Because a check cannot be read on MariaDB before 10.2.22, one created outside SchemaSmith is not dropped ahead of a column it reads, so removing that column fails with the engine's error; drop the check in a `Before` script |
| **Invisible index** (`INVISIBLE`; MariaDB `IGNORED`) | MySQL 8.0 / MariaDB 10.6 | stores the index *visible* — the visibility clause is suppressed — + records a downgrade. The modified-index compare ignores the visibility difference below the floor, so re-deploys stay idempotent instead of churning the index every run |
| **Invisible column** (`Column.Invisible`) | MySQL 8.0.23 / MariaDB 10.3 | stores the column *visible* — the `INVISIBLE` clause is suppressed — + records a downgrade. The modified-column compare ignores the visibility difference below the floor, so re-deploys stay idempotent instead of churning the column every run |
| **Descending index key parts** (`… DESC`) | MySQL 8.0 / MariaDB 10.8 | stores the key part ascending (the engine silently does so anyway) + records a downgrade |
| **Automatic table-data delivery** | MySQL 8.0 | on MariaDB 10.2 uses a recursive-CTE shred (full support); below the MySQL floor, skips delivery with a clear log — use manual data scripts. MariaDB patches whose `JSON_TABLE` keeps string escapes literally (MDEV-27412: 10.6 before 10.6.20, 10.11 before 10.11.10, 11.2 before 11.2.6, 11.4 before 11.4.4, 11.6 before 11.6.2, and every 10.7–10.10, 11.0, 11.1, 11.3 and 11.5 patch) use the same shred, which is slower on large tables |
| **Column `DEFAULT` expression** (a function or expression default, not a literal) | MySQL 8.0.13 (MariaDB: at the 10.2 floor) | **skips the whole column**, not just the default + records a downgrade — see the warning below |
| **Functional / expression index** (a key part that is an expression) | MySQL 8.0.13 (MariaDB: no equivalent at any version) | skips the index + records a downgrade. A multi-valued index (`CAST(... AS ... ARRAY)`) needs MySQL 8.0.17, and below it is skipped the same way |
| **Column SRID restriction** (`SRID n` on a spatial column) | MySQL 8.0.3 (MariaDB: no equivalent at any version) | creates the column without the SRID restriction + records a downgrade |
| **Long unique key** (`UNIQUE ... USING HASH`, extracted from MariaDB 10.4+) | MariaDB 10.4 | refuses the deploy by name before anything is created, under either policy. InnoDB on 10.2/10.3 cannot enforce the key, and skipping it would drop the uniqueness. Only a key too wide for a B-tree is refused (a `TEXT`, `BLOB` or `JSON` column used in full, or a character column over 768 characters); a narrower one is built as a B-tree, as it always was |
| **Application-time period** (`PERIOD FOR`) | MariaDB 10.4.3 (MySQL: no equivalent at any version) | creates the table without the period + records a downgrade |
| **Temporal key** (a unique or primary key with `WithoutOverlaps: true` over a period) | MariaDB 10.5.3 (MySQL: no equivalent at any version) | creates the key over the period's end and start columns, without `WITHOUT OVERLAPS` + records a downgrade |
| **Vector index** (`IndexType: VECTOR`) | MariaDB 11.7 (MySQL: no vector index in the Community server at any version) | skips the index + records a downgrade |
| **Explicit system-time columns** (declared `GeneratedAlways` `RowStart` / `RowEnd` on an existing table that has the implicit pair) | MariaDB 11.7 (MySQL: no system versioning at any version) | keeps the table's hidden `row_start` / `row_end` + records a downgrade. A new table takes the declared columns on every version that has system versioning |
| **Table-level system versioning** (`WITH SYSTEM VERSIONING`) | MariaDB 10.3 (MySQL: no equivalent at any version) | creates an ordinary, non-versioned table + records a downgrade |
| **`SYSTEM_TIME` partitioning by count or with `STARTS`** (a `SYSTEM_TIME` table with no partition list, or with `StartsAt`) | MariaDB 10.5 (MySQL: no equivalent) | creates the versioned table without its `SYSTEM_TIME` partitioning + records a downgrade. MariaDB 10.3 and 10.4 accept only a list that names every partition, which deploys there |
| **`COLLATE` on a generated column** | MariaDB 10.2.37 / 10.3.28 / 10.4.18 / 10.5.9, on each line (MySQL: always) | creates the column in its character set's default collation (the set read from the `Collation` when `CharacterSet` is not declared) + records a downgrade; earlier patches reject the clause, and a redeploy leaves the column as it is |
| **`SYSTEM_TIME` partitioning with `AUTO`** | MariaDB 10.9.1 (MySQL: no equivalent) | creates the partitioning without `AUTO` + records a downgrade: the history is still partitioned, and new history partitions are added by hand |
| **Per-column history exclusion** (`WITHOUT SYSTEM VERSIONING`) | MariaDB 10.3.4 (MySQL: no equivalent at any version) | creates the column without the exclusion + records a downgrade — the column survives, the exclusion does not |
| **Declared sequence** (`Sequences/*.json`) | MariaDB 10.3 (MySQL: no equivalent at any version) | skips the sequence + records a downgrade |
| **Sequence data type** (`DataType` other than `bigint`) | MariaDB 11.5 | creates the sequence as a signed `bigint` + records a downgrade |
| **Persisted server variable** (`Variable` in `ServerSettings.json`) | MySQL 8.0 (MariaDB: no `SET PERSIST` at any version) | sets the variable with `SET GLOBAL`, which takes effect now and is lost at the next restart, and warns that the value reverts; the next deploy after a restart sets it again |

> **A `DEFAULT` expression below MySQL 8.0.13 costs you the column, not the default.** Most degrades in this table relax an aspect and keep the object; this one skips the whole column, so under the default `warn` the deploy completes (exit `1`, outcome `Incomplete`) and a column your package declares is simply not there. If any table targets MySQL below 8.0.13 and uses an expression default, either give it a literal default or set `Target:UnsupportedFeaturePolicy=fail`.

> **"No equivalent at any version" is not the same as "old".** Several rows above are not version gates at all — MySQL has no application-time periods or system versioning at *any* release, and MariaDB has no SRID restriction or functional index at any release. Those degrade on every target of that platform, current versions included, which is why they appear here rather than reading as legacy concerns.

**One more routes through the same policy but is gated on the server's filesystem, not its version.** **Page compression** (`Compression`, MySQL only) needs a data directory on a filesystem that supports hole punching, and MySQL refuses it anywhere else with error 4029 — a Windows data directory, for one. Under `warn` the table is created without its `COMPRESSION` option and the downgrade is recorded; under `fail` the deploy stops. A changed `Compression` on an existing table is applied with `ALTER TABLE`, which compresses the pages written from then on; the pages already there keep theirs until the table is rebuilt.

The version-sensitive catalog reads (CHECK constraints, index visibility) are branched so they parse on the older server too, and integer display widths / FK default actions are normalized on compare so an unchanged table doesn't phantom-modify across versions. The end state is identical — deploy the same package to MySQL 5.7.16 through current, or MariaDB 10.2.13 through current, and you get the same database, minus only the features the target genuinely cannot support (which the deployment summary names).

### MariaDB (MySQL family) — where the native DDL diverges

MariaDB is its own platform (`Platform: MariaDb` in `Product.json`), with its own native DDL generation. It shares dialect kinship and much of the same engine base with MySQL -- close enough that the two are often described together as the "MySQL family" -- but that kinship is dialect similarity, not package portability. You select the platform (`SqlServer`, `PostgreSQL`, `MySQL`, or `MariaDb`), and SchemaSmith emits the correct native DDL for that target; a package built for MySQL does not deploy to MariaDB, and vice versa.

Within that shared family, three DDL surfaces diverge between the two engines:

| Feature | MySQL | MariaDB |
|---------|-------|---------|
| **Invisible indexes** | `INVISIBLE` keyword; visibility read back from `INFORMATION_SCHEMA.STATISTICS.IS_VISIBLE` | No `INVISIBLE` keyword -- an index is hidden with `CREATE INDEX … IGNORED`; visibility read back from the inverted `INFORMATION_SCHEMA.STATISTICS.IGNORED` column (`'YES'` = ignored/invisible) |
| **Invisible columns -- NOT NULL default requirement** | Permits `col INT NOT NULL INVISIBLE` with no `DEFAULT` | Rejects a `NOT NULL INVISIBLE` column with no `DEFAULT` (engine error 4108, "must have a default value") -- give it a `Default`, or leave it nullable. SchemaSmith does not pre-validate this; the engine's own error passes through unmodified |
| **Dropping CHECK constraints** | `ALTER TABLE … DROP CHECK name` (MySQL 8.0.16+) | Rejects `DROP CHECK` -- uses the generic `ALTER TABLE … DROP CONSTRAINT name` |
| **Column-default normalization** | Canonical form -- no normalization needed | `INFORMATION_SCHEMA.COLUMNS.COLUMN_DEFAULT` reports differently: quotes string literals, emits a literal `NULL` marker for a no-default nullable column, and adds parens to function defaults (`current_timestamp()`); SchemaSmith folds these back to the MySQL canonical form so an unchanged column doesn't phantom-modify on every deploy |

SchemaSmith detects each target's platform and emits the right native form automatically -- the divergence above is handled for you, not something you configure.

> **MariaDB 11.4+ default collation — a note for your own SQL.** This one is not about the DDL SchemaSmith generates; it's about comparison SQL *you* write in migration scripts, After Scripts, or `ValidationScript`. MariaDB 11.4 changed the default collation for `utf8mb4` to `utf8mb4_uca1400_ai_ci`. When you compare a string produced at runtime (for example a value derived from `JSON_TABLE`, which takes that new default) against a table column stored under a different collation, MariaDB raises `Illegal mix of collations` rather than coercing. If you hit this on MariaDB 11.4+, add an explicit `COLLATE` to one side of the comparison (e.g. `WHERE t.name = j.name COLLATE utf8mb4_general_ci`) so both operands share a collation. (Distinct from a `latin1` *target database* charset, which SchemaSmith handles internally.)

### Name case on MySQL

MySQL and MariaDB decide whether two names are the same object from the server setting `lower_case_table_names`. SchemaSmith asks the server and follows its answer, so one package deploys the same way whichever setting the target runs.

| Setting | Database and table names | Usual default on |
|---------|--------------------------|------------------|
| `0` | Case-sensitive: `Orders` and `orders` are two tables | Linux |
| `1` | Stored in lowercase; any spelling finds the table | Windows |
| `2` | Stored as declared, compared case-insensitively | macOS |

Column, index, CHECK and foreign-key names are case-insensitive on every setting. When the server holds one of them under a spelling that differs from your package only in case, SchemaSmith keeps the object and its data and converges it to your package's spelling. MySQL renames the index; MariaDB drops and re-creates it instead, because a case-only index rename corrupts the index dictionary on some MariaDB versions. On MariaDB, an index that starts with a foreign key's column keeps its existing spelling, because the engine will not drop an index a foreign key depends on.

**One exception, on older MariaDB patches.** From 10.3 until 10.6.26, 10.11.17 and 11.4.11 (and the series between them, which never received the fix), MariaDB cannot change the case of an index's name while a foreign key needs that index: the statement runs and the old spelling stays. On those versions SchemaSmith leaves such an index under its existing spelling and warns, naming it, rather than rebuilding the table on every deploy to no effect. The index, the key and their data are untouched; only the spelling differs from your package. Upgrade the server to converge it.

A server on setting `1` or `2` has two consequences worth knowing:

- **Extraction:** SchemaTongs run against a server on setting `1` writes lowercase table names, because the server holds no other spelling. Setting `2` keeps the declared spelling.
- **Case-colliding tables:** a template that declares two tables whose names differ only in case is refused (exit code `2`) on a server on setting `1` or `2`, before any database is touched -- the server would hold one table for both. Variants gated by `ShouldApplyExpression` are not a collision. [`--Validate`](validate.md) reports such a pair as `SS-DUP-001` whatever the target.

### Triggers and views on MySQL and MariaDB

Two things a deploy does on this family that the other engines do not, because the engines give no other way:

- **A changed trigger is dropped and created again.** Neither engine can alter a trigger in place, so a trigger script is `DROP TRIGGER IF EXISTS` followed by `CREATE TRIGGER`, and a row written to the table between the two statements is not seen by the trigger. The window is one statement wide and exists only on a deploy that changes the trigger: an unchanged script is not re-run (see [Unchanged Object Scripts](#unchanged-object-scripts)). Deploy a trigger change when the table is quiet, or inside the maintenance window the change already needs.
- **A redeployed view belongs to the deploying account.** `CREATE OR REPLACE VIEW` records the account that ran it as the view's `DEFINER`, so a view created by one account and redeployed by another changes definer, and with it whose privileges a `SQL SECURITY DEFINER` view runs under. A view whose script carries an explicit `DEFINER` clause keeps it, provided the deploying account may set it.


### Server settings on MySQL and MariaDB

A MySQL or MariaDB server can be configured in ways that change how SQL is read and how columns and data behave.
SchemaSmith runs its own work under a known setting for each of those, and puts the session back afterwards. Your
scripts (Before, After, Objects, migration scripts and `ValidationScript`) always run under the server's own settings.

| Server setting | What SchemaSmith does |
|---|---|
| `sql_mode` | Creates its procedures and delivers data under your server's mode with the flags that change how SQL text is read taken out: `ANSI_QUOTES`, `PIPES_AS_CONCAT`, `NO_BACKSLASH_ESCAPES`, `IGNORE_SPACE`, the combination modes `ANSI`, `ORACLE`, `MSSQL`, `DB2`, `POSTGRESQL` and `MAXDB`, `NO_KEY_OPTIONS`, `NO_TABLE_OPTIONS`, `NO_FIELD_OPTIONS`, `EMPTY_STRING_IS_NULL`, `SIMULTANEOUS_ASSIGNMENT`, `HIGH_NOT_PRECEDENCE`, `REAL_AS_FLOAT` and `PAD_CHAR_TO_FULL_LENGTH`. Strictness flags such as `STRICT_TRANS_TABLES`, `NO_ZERO_DATE` and `ONLY_FULL_GROUP_BY` stay as your server has them. When the server's mode changes, the next run re-creates the procedures. |
| `explicit_defaults_for_timestamp` | Turned on while tables are created and altered, so a `TIMESTAMP` column gets exactly the default it declares. With it off, the default on MySQL 5.7 and MariaDB before 10.10, the server would invent one. A few MariaDB versions (10.2, 10.3 and early 10.4 to 10.6 patches) do not let a session change it, and MySQL 5.7 lets only an account with `SUPER` change it (a managed service's admin user has no `SUPER`); there the deploy logs a note, and a `TIMESTAMP NOT NULL` column needs its default declared. |
| `time_zone` | DataTongs extracts at `+00:00` and records that on the delivery it configures (`TimeZone`). Delivery uses the recorded zone, so `TIMESTAMP` values arrive unchanged whatever zone either server runs in. A delivery without `TimeZone` runs in the session's zone. |
| `sql_mode` during data delivery | `NO_AUTO_VALUE_ON_ZERO` is added, so a row whose `AUTO_INCREMENT` key is `0` keeps `0`. |
| `sql_require_primary_key` (MySQL), `innodb_force_primary_key` (MariaDB) | SchemaSmith's own tables all have primary keys. Your tables must declare one, because the server refuses any table without it. |
| `sql_generate_invisible_primary_key` (MySQL 8.0.30+) | A table created without a primary key gets the server's invisible `my_row_id` key. Extraction leaves it out, a deploy never drops it, and a primary key you declare replaces it. See [Generated invisible primary keys](schema-packages.md#generated-invisible-primary-keys-mysql). |
| `information_schema_stats_expiry` (MySQL 8.0+) | Read past for `AUTO_INCREMENT`, on deploy and on extraction, so a stale statistics cache cannot hide the table's current value. |
| `lower_case_table_names` | See [Name case on MySQL](#name-case-on-mysql). |

### Upgrading MySQL or MariaDB under a package

A package that deploys cleanly today can stop deploying after the server is upgraded, because a newer engine refuses
something the older one accepted. SchemaSmith's own DDL is kept to forms every supported version accepts; these are
the changes that reach your declarations and your own scripts. Each was checked on the version named unless it says
"release notes".

**MySQL**

| From | What changes | What to do |
|---|---|---|
| 8.4 | `AUTO_INCREMENT` on a `FLOAT` or `DOUBLE` column is refused (`1063 Incorrect column specifier`). | Make the column an integer type. |
| 8.4 | `SET_USER_ID` is gone; setting another account as a routine's or view's `DEFINER` needs `SET_ANY_DEFINER`, and naming an account that does not exist needs `ALLOW_NONEXISTENT_DEFINER` (8.2 per release notes). | Grant the deploying account the new privilege if your scripts carry `DEFINER` clauses. |
| 8.4 | A foreign key whose related columns are not a whole primary or unique key is refused while `restrict_fk_on_non_standard_key` is on, its default (`6125`). | `--Validate` warns (`SS-FK-008`); point the key at a whole key. |
| 8.4.11 | With `sql_require_primary_key` on, a table whose only key is `UNIQUE` over `NOT NULL` columns is accepted (8.0 refuses it). | Nothing; on 8.0 such a table still needs a primary key. |
| 9.6 | `MD5()`, `SHA1()` and `SHA()` are removed (checked on 9.7: `1305 FUNCTION ... does not exist`). | `--Validate` warns where a column, check, index or partitioning expression calls one (`SS-COL-004`); use `SHA2()`. Your own scripts need the same change. |
| 9.7 | `enable_cascade_triggers` exists, off by default: triggers do not fire for rows changed by a foreign key's cascade. | Nothing changes unless it is turned on, and then a cascade fires triggers it did not before. |
| 9.5 | `INTERPRET_UTF8_AS_UTF8MB4` is an `sql_mode` flag; with it set, a declared `utf8` means `utf8mb4`. | SchemaSmith writes a declared `utf8` as `utf8mb3`, so the columns it creates keep the character set the package declares. In your own scripts `utf8` means `utf8mb4` while the flag is set. |
| 9.7 | A stricter row-size check refuses some very wide tables (release notes). | Split the table or move wide columns to `TEXT`/`BLOB`. |
| current patches | Widening an indexed column past 767 bytes on a `COMPACT` or `REDUNDANT` row format is refused (`1071`; 8.0.46, 8.4.11, 9.7.2); older patches allowed it. | Use `DYNAMIC` (the default) or keep the column narrow enough. |
| 8.0.29 | Before it, from 8.0.23, the catalog leaves an invisible column out of a foreign key's column list, so extraction writes the key short. | Extract from 8.0.29 or later. |
| 8.0.23 | Before it, the catalog shows no default for a `TEXT`, `BLOB` or `JSON` column whose default is an expression such as `('x')` (checked on 8.0.22): extraction writes no default, and every deploy re-applies the declared one with `MODIFY COLUMN`. | Run 8.0.23 or later, or give the default to a `VARCHAR` column instead. |
| 8.0.23 | Before it, inside a stored procedure or function, `SET @v := (SELECT ...)` gives `NULL` from its second run in a session on 8.0.22 (checked on 8.0.22; 8.0.21 is correct). | Nothing for SchemaSmith's own routines. In yours, write `SELECT (SELECT ...) INTO @v`. |
| 8.0.21 | Before it, `JSON_TABLE` misreads scalars: a JSON `null` into a number column fails the insert under strict mode (before 8.0.20), into a text column it becomes the text `null`, and an integer of 2³¹ or more wraps with no warning (before 8.0.13). | Nothing for data delivery, which reads each value as JSON on those patches and converts it itself, including in a DataTongs script generated on a later MySQL: SchemaQuench rewrites its row source when it runs the script there. Your own `JSON_TABLE` scripts need the same care. |
| 8.0.14 | Before it, the catalog reports a foreign key's referenced column in lowercase. | Nothing: extraction and rebuilds look the column up and keep its declared case. |
| 8.0.12 | From it, a plain index on a geometry column is created `SPATIAL`; on 8.0.11 it is a `BTREE` prefix index (checked on 8.0.11 and 8.0.22). | Declare the index `SPATIAL` to get the same index on every patch. |
| 8.0.41 | Patches before it carry engine fixes for changes SchemaSmith makes: expression defaults added or changed by `ALTER TABLE` (8.0.19, 8.0.22, 8.0.24), a collation change under a unique index (8.0.20), views over views or using `ROLLUP` (8.0.24, 8.0.26), `INSTANT` column changes (8.0.30, 8.0.31), and rows lost by an `INPLACE` rebuild (8.0.41) (release notes). | Run the latest 8.0 patch you can. On an older one, check its release notes for the features you use. |

`VALUES()` inside `ON DUPLICATE KEY UPDATE` is deprecated (warning `1287`) but still runs through 26.7; SchemaSmith's own
scripts use it.

**MariaDB**

| From | What changes | What to do |
|---|---|---|
| 11.4 | The default `utf8mb4` collation is `utf8mb4_uca1400_ai_ci` (Debian and Ubuntu packages from 11.3.2). | See the collation note under [MariaDB (MySQL family)](#mariadb-mysql-family--where-the-native-ddl-diverges); an extraction carries it, see [SchemaTongs](schematongs.md#deploying-an-extraction-to-an-older-server). |
| 11.8 | `innodb_snapshot_isolation` is on by default: a transaction that reads a row another transaction changed after its snapshot gets error `1020` instead of reading past it. | Retry such transactions in your own scripts, or turn the setting off. |
| 11.8 | A column with `CHARACTER SET x COMPRESSED` is refused; `COMPRESSED CHARACTER SET x` still works. | Reorder it in your scripts. SchemaSmith writes the type, with any `COMPRESSED`, before the character set. |
| 12.3 | `CONVERSION` and `TO_DATE` are reserved words: a table or column of that name must be quoted. | The DDL SchemaSmith writes quotes table and column names; quote them in your scripts. |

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

See exactly what SchemaQuench would do before it touches a single table. Set `WhatIfONLY` to `true` to perform a dry run. In WhatIf mode:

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
- **Scripts are listed.** Setup scripts are logged as `Would APPLY`, object and migration scripts as `Would APPLY` or `Would SKIP`, table-data scripts as `Would DELIVER` and product scripts as `Would Quench`. Template query tokens are not resolved, so an object script that uses one is always previewed as would-apply, never as unchanged; a migration script is matched by its path instead, so one already recorded is still previewed as a skip. Product query tokens are resolved, as on a real run. Setup scripts and the version stamps are named, not run.
- **Unchanged is a skip.** The stamps are read and a script that would not re-run is reported `SKIP (unchanged)`; nothing is recorded. See [Unchanged Object Scripts](#unchanged-object-scripts).
- **Deliveries are decided.** Delivery gates are evaluated and each delivery is reported as it would run or be skipped. See [Gated deliveries and variants](#gated-deliveries-and-variants).
- **No copy check on MySQL.** The scratch-copy comparison of an expression SchemaSmith has not recorded is skipped on MySQL and MariaDB, where the copy would be a real table, so such an expression previews as a change there. See [Expression change detection](#expression-change-detection).
- **No mode on MySQL rows.** A MySQL or MariaDB preview row carries no `OnlineApply` `mode`, because only the engine can say which form it accepts. See [objectChanges](deployment-summary-report.md#objectchanges--what-actually-changed).
- **Refusals still fire.** What the real run would refuse, the preview refuses: a table [another product owns](#table-ownership), a [rebuild](configuration.md#when-schemaquench-refuses) of a temporal, CDC, change-tracked, replicated or ledger table (SQL Server), a published, inherited or partitioned one (PostgreSQL) or a system-versioned one (MariaDB), a partitioned table due for drop by absence, a `DataDirectory` move or removal of `IsSystemVersioned` (MySQL, MariaDB), an Always Encrypted change, a CDC change a change table cannot take, and a column change blocked by a dependent the package does not declare. The exceptions are the MySQL and MariaDB foreign-key and rename refusals in [Column Changes](#column-changes), which run only on a live deploy.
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
decisions as a preview and reports whether the plan is empty.

```bash
SchemaQuench --Drift
```

| Exit code | Meaning |
|---|---|
| `0` | No drift: a deploy with these settings would change nothing on any target. |
| `5` | Drift: a deploy would change something on at least one target. |
| `2` | A target failed or could not be checked, which wins over `5`. |

`1` still means a target lacks a feature the package declares, and `--ExitNonZeroOnWarning` still turns only a `0` into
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
  [`PreventDrop`](#preventdrop) kept (`extra`). An `unverifiable` target is logged as a warning, since nothing counted is not the same as matching: it exits `0`, or `1` under [`--ExitNonZeroOnWarning`](configuration.md#exit-codes).
- **Left out:** Setup scripts, data delivery and the version stamp, which act on every deploy by design, and scripts
  that run every deploy (`[ALWAYS]` and product Before/After scripts, and an object script that can never be
  [stamped](#unchanged-object-scripts), such as one in a folder declared without an `ObjectType`).

**Narrowing it -- `--DriftFailOn:<list>`.** A comma list of actions (`create`, `modify`, `drop`) and object types
(`table`, `column`, `index`, `constraint`, `foreignKey`, `statistic`, `xmlIndex`, `fullTextIndex`, `sequence`,
`domainType`, `domainConstraint`, `enumType`, `enumValue`, `temporal`, `changeDataCapture`, `changeTracking`,
`database`, `schema`, `indexedView`, `materializedView`, `event`, `period`, `serverSetting`, `databaseSetting`, `modules`, `migrations`). A change counts
when its action and its type are both listed; each side defaults to all, except `migrations`, which counts only when
named. The default is `create,modify,drop,modules`. `--DriftFailOn:drop` gates on removals only;
`--DriftFailOn:migrations` fails a target whose release is not deployed yet. An unknown word stops the run, exit `2`.

### How it reads the targets

The first line of the run says which tier ran and why.

| Tier | When | Engines | What the target sees |
|---|---|---|---|
| 0 | `KindleTheForge: false` | All four | Nothing that stays: the run's own audit rows, and what a [WhatIf](#whatif-mode) run writes and puts back. The helpers already there answer, after a check that they are this build's: missing or out of date fails the target, exit `2`. |
| 1 | Kindling on | SQL Server, PostgreSQL | Nothing. Everything -- the kindle included -- runs on one connection in one transaction that is always rolled back. |
| 2 | Kindling on, `Target:DriftHelperDatabase` set | MySQL, MariaDB | Nothing. The helpers are kindled into that database, the target's ownership, stamps, run migrations and expression map are copied into it, and the target is read from there. |

MySQL and MariaDB commit DDL on their own, so they have no tier 1: with kindling on and no helper database, `--Drift`
is refused, naming both ways out. The helper database must exist and the drift account must own it; SchemaQuench does
not create it. Name it with `"DriftHelperDatabase"` in the `Target` section or `SmithySettings_Target__DriftHelperDatabase`.

**Rights.** Tier 0 needs read access and the rights a [WhatIf](#whatif-mode) run needs on SchemaSmith's own tables; on SQL Server the scratch-copy check of an [expression](#expression-change-detection) SchemaSmith has not recorded also needs `CREATE TABLE` and `ALTER` on the table's schema, and without them such an expression counts as drift.
Tier 1 needs the rights of a deploy, since the kindle runs before it is rolled back. Tier 2 needs read access to the
target and ownership of the helper database.

**Locks.** A tier-1 kindle holds its locks until the rollback, so tier-1 targets of one database run one at a time and
`Target:LockTimeoutSeconds` defaults to `10` for the check: a blocked statement fails the target rather than waiting.
Targets sharing a helper database take turns too.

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
| Infrastructure | KindleTheForge runs to sync helper procedures | Skipped -- existing infrastructure assumed correct |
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

- **`KindleTheForge: false`** -- Skip redeployment of SchemaSmith's helper procedures and tracking table. The infrastructure is already in place from the most recent full release; a data fix doesn't need to touch it. Also reduces the DDL permissions the deployment user needs.
- **`UpdateTables: false`** -- Skip the table-quench phase entirely. The partial package doesn't contain table JSON; this flag stops SchemaQuench from interpreting their absence as "drop everything." Combined with `DropTablesRemovedFromProduct: false`, it closes both paths to unintended structural changes.
- **`DropTablesRemovedFromProduct: false`** -- Tables not in the partial package must not be dropped. A datafix package with two migration scripts and no table JSON would otherwise signal "the product has no tables" and trigger a mass drop.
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

On MySQL and MariaDB the helper tables are created `ROW_FORMAT=DYNAMIC` whatever the server's `innodb_default_row_format`, because several of their keys index a column wider than the 767 bytes `COMPACT` and `REDUNDANT` allow. MySQL 5.7 and MariaDB 10.2 with `innodb_large_prefix` turned off hold `DYNAMIC` to 767 bytes too, and kindling stops with "Specified key was too long"; turn it back on (its default) before deploying.

**When to set false:** Partial-package datafix deployments flip this off along with the rest of the datafix profile. See [Partial-Package Deployments (Data Fixes)](#partial-package-deployments-data-fixes) for the full profile and the reasoning behind each flag.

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

**The tables.** Six on SQL Server and PostgreSQL, seven on MySQL and MariaDB:

| Table | What it holds |
|---|---|
| `KindleStamp` | One row: a hash of the helper scripts as installed. Compared at the start of every quench to decide whether kindling has anything to do. |
| `CompletedMigrationScripts` | The run-once record: one row per migration script that has applied, per product, template and tenant schema. See [Migration Script Tracking](#migration-script-tracking). |
| `ScriptStamp` | For each object script that applied, a hash of its text and a hash of the engine's rendering of the object it created, so an unchanged script is not re-run. See [Unchanged Object Scripts](#unchanged-object-scripts). |
| `ExpressionMap` | For each check, computed or generated column, default or predicate SchemaSmith applied: the text you declared, the text the engine stored, and the engine version (and compatibility level) at the time. See [Expression change detection](#expression-change-detection). |
| `ProductOwnership` | Which product owns a table, index, materialized view or event (and, on PostgreSQL, which template; on MySQL and MariaDB the template is recorded for a scheduled event and left empty for tables and indexes), and the table's sticky `PreventDrop` marker. On SQL Server only memory-optimized tables are recorded here, by product alone; everything else carries its ownership as an extended property. See [Table Ownership](#table-ownership). |
| `ChangeAudit` | A working queue, not a history: each procedure writes a row per object it changed (or, under WhatIf, would change) tagged with its session id, and SchemaQuench reads and deletes its own session's rows at the end of each work unit to build the [deployment summary](deployment-summary-report.md). Rows a session that died left behind are discarded at the start of the next run that reuses its id. |
| `DeploymentHistory` | One row per deployment of a template to the database: when, from what, by whom and how it ended. See [Deployment Record](#deployment-record). |
| `RebuildSetAsideForeignKeys` | During a [table rebuild](configuration.md#rebuildpolicy), the foreign keys other tables hold against the table, set aside until the foreign-key pass puts them back. Empty between deployments. |
| `StatusMessages` (MySQL and MariaDB only) | The progress lines the procedures write as they go, since a procedure on these engines cannot print to the client. SchemaQuench reads them during a step and deletes its session's rows afterwards; anything older than an hour is cleared whenever kindling re-installs the routines. |

On MySQL and MariaDB the names are `SchemaSmith_KindleStamp`, `SchemaSmith_CompletedMigrationScripts`, and so on; the quench steps also create session temporary tables with a `_SchemaSmith_` prefix, which exist only for the connection and are dropped as each work unit ends.

**The routines.** The quench procedures listed under [Modular Quench Procedures](#modular-quench-procedures), the functions they share, the procedures that generate table and view JSON for SchemaTongs, and the gate functions that tell the table pass what the detected version supports. Kindling runs about eighty scripts on SQL Server, seventy on PostgreSQL and a hundred and ten on MySQL and MariaDB; apart from the ones that create the schema and the tables, each creates between one and six routines. On SQL Server, a database below compatibility level 130 or a server older than SQL Server 2017 gets the XML-ingest set instead, as does any database when [`Target:CompatEncoding`](#forcing-the-encoding) is `legacy` (`modern` forces the JSON set): `BootstrapTableQuench`, `IndexOnlyQuench` and `IndexedViewQuench` come in XML versions under the same names, `GenerateTableXml` and `GenerateIndexedViewXml` are installed instead of the two JSON generators, and `fn_FormatJson` is left out. MariaDB receives its own versions of twenty MySQL routines (nineteen below 10.2.22, where it keeps MySQL's `SchemaSmith_ColumnLevelCheck`), again under the same names, for the catalog views and syntax the two engines do not share. The PostgreSQL routines run with the caller's rights; on MySQL and MariaDB sixteen are declared `SQL SECURITY DEFINER` and run with the rights of the account that kindled them.

**When kindling runs.** On every work unit, as step 4 of the [database quench sequence](#database-quench-sequence), after the target's version is detected and the folder gates have run, under a lock per database (`sp_getapplock`, `pg_advisory_lock` or `GET_LOCK`) so parallel work units on one database install once. The stamp is a hash of the scripts exactly as they would be installed, with the session `sql_mode` folded in on MySQL and MariaDB, and it is compared with the `KindleStamp` row. A match returns after one read; anything else re-installs every routine and rewrites the stamp. So whatever changes the installed text re-kindles: a SchemaSmith release whose helper scripts changed, a different `sql_mode`, and [`ForceReKindle`](#forcerekindle), which skips the comparison. On SQL Server the text also depends on the ingest encoding, the detected major version, whether the server reports XML compression and the unsupported-feature policy, so a change to any of them re-kindles there; on MariaDB it depends on whether the server has `INFORMATION_SCHEMA.CHECK_CONSTRAINTS`. PostgreSQL, MySQL and MariaDB read the server version and the policy at run time instead: a changed policy never re-kindles there, and a server upgrade does so only through a changed `sql_mode` or, on MariaDB, that view. `KindleTheForge: false` skips the step entirely, as does `SkipKindlingForge` passed as the first command-line argument; a `--WhatIf` run kindles like a real one.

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
> What stays behind: the `ProductName` and `PreventDrop` extended properties on your tables, the `ProductName` property on your indexes and the `SchemaSmith_Product` property on your indexed views -- the ownership marks. They are harmless, and `sys.sp_dropextendedproperty` removes them object by object.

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

## Deployment Record

Every deployment leaves a row in the target's `SchemaSmith.DeploymentHistory` table (`SchemaSmith_DeploymentHistory` on MySQL and MariaDB): one row per template deployed to a database, or per schema for a schema template. It answers, with a query on the database itself, when it was last deployed, from which release, by whom and how that ended, when the deployment summary from that day is somewhere else.

A row is written as `Started` before the first change, on its own connection, so a run that dies a moment later still leaves it. When the target finishes it becomes `Success`, `Failed`, or `Incomplete` (a feature the target could not take was downgraded), with the finish time and how many changes the run applied. `--WhatIf`, `--Drift`, `--Validate`, `--TestConnection` and `--PreviewTargets` write nothing. SchemaQuench never reads the table to decide anything, and writing it never fails a deployment: a write that does not go through is one warning.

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

| Setting | Default | Effect |
|---|---|---|
| `DeploymentHistory` | `on` | `off` writes nothing. The table is there either way, as an empty helper table. |
| `DeploymentHistoryRetentionDays` | `400` | After each deployment, this product's rows that started longer ago than this are removed. `0` keeps everything. |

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
- **Uses its own tables.** `KindleStamp` is read on every run; `CompletedMigrationScripts` is read before each tracked slot and written after each script (see [When the record cannot be read or written](#when-the-record-cannot-be-read-or-written)); `ScriptStamp` is read before and written after each object script; `ExpressionMap` is written at the start of the table work, for an existing expression a scratch copy of its table proves unchanged, and again at the end, for what the run applied -- a failure at the end is logged, not fatal, while one at the start fails the step; `ChangeAudit` is written by the procedures and read and cleared by SchemaQuench; `StatusMessages` likewise on MySQL and MariaDB.
- **Changes your tables.** With `UpdateTables` on, the procedures create, alter, rename and drop tables, columns, indexes, constraints and statistics in every schema the package declares, and write descriptions and ownership marks on them. What else they execute depends on the engine, below.
- **Runs your scripts.** Object, migration, setup and product scripts run as written, under the deploy login. A script that creates a trigger, event, procedure or function needs the engine's right to do so.

> **SQL Server:** kindling runs `CREATE SCHEMA SchemaSmith` once, then `CREATE PROCEDURE`, `CREATE FUNCTION` and `CREATE TABLE` in it. The table steps run `CREATE`, `ALTER` and `DROP` on tables, indexes, constraints and statistics in the product's schemas, `sp_rename` for an `OldName`, and `sp_addextendedproperty`, `sp_updateextendedproperty` and `sp_dropextendedproperty` for the ownership marks (`ProductName` and `PreventDrop` on your tables, `ProductName` on your indexes, `SchemaSmith_Product` on your indexed views) and for the `MS_Description` and other extended properties your package declares on tables, columns, constraints and indexes, and the descriptions of indexed views and their indexes. Declared features add their own statements: `sys.sp_cdc_enable_table` and `sys.sp_cdc_disable_table` for Change Data Capture, which SQL Server restricts to members of `db_owner`; `ALTER TABLE … ENABLE / DISABLE CHANGE_TRACKING`; `ALTER TABLE … SET (FILESTREAM_ON = …)` and FILESTREAM columns; `ALTER TABLE … SET (SYSTEM_VERSIONING = …)` for temporal tables; ledger tables created `WITH (LEDGER = ON)`. A table rebuild under [`RebuildPolicy`](configuration.md#rebuildpolicy) creates, fills, renames and drops a copy of the table. Enabling CDC or Change Tracking on the *database* is never done by SchemaSmith; a [`Setup` script](#the-setup-slot) of yours does that.

> **PostgreSQL:** kindling runs `CREATE SCHEMA IF NOT EXISTS "SchemaSmith"`, which needs `CREATE` on the database the first time, then `CREATE OR REPLACE PROCEDURE`, `CREATE OR REPLACE FUNCTION` and `CREATE TABLE` in that schema, which the role that created the schema owns; each time it installs, it also runs `DROP PROCEDURE IF EXISTS` and `DROP FUNCTION IF EXISTS` for the signatures some routines had in earlier releases. Every helper runs with the caller's rights -- none is `SECURITY DEFINER` -- and PostgreSQL lets only a table's owner, or a member of the owning role, run `ALTER TABLE`, `CREATE INDEX` on it, `COMMENT ON` it or set its `REPLICA IDENTITY`, so the deploy role must own the product's tables or be a member of the role that does. The table steps also use `CREATE TEMPORARY TABLE` (the database's `TEMPORARY` privilege), and a column type change that takes a published table out of its publication and back runs `ALTER PUBLICATION`, which only the publication's owner may do.

> **MySQL and MariaDB:** kindling runs `DROP` and `CREATE PROCEDURE` and `FUNCTION` in the target database, `CREATE TABLE` for the `SchemaSmith_*` tables and `CREATE TEMPORARY TABLE` for the working set, so the account needs the right to create routines, tables and temporary tables there. With binary logging on, the server's own rule for who may create a stored function applies (`log_bin_trust_function_creators`, or the privilege your version substitutes for it). Sixteen of the routines are `SQL SECURITY DEFINER`, so they keep running with the kindling account's rights after a lower-privilege account takes over the deploys. The table steps run `CREATE`, `ALTER`, `DROP` and `RENAME TABLE`, `CREATE INDEX` and `ALTER TABLE … ADD CONSTRAINT … FOREIGN KEY` in the database; a declared event runs `CREATE EVENT` and `DROP EVENT`; and the permission carry-across reads `mysql.procs_priv` to see a routine's grants before a script drops it -- an account that cannot read it is told so and the deploy continues without them.

**CreateIfMissing** provisions databases and schemas and needs the rights that implies; see [CreateIfMissing](#createifmissing).

**WhatIf needs the same.** A `--WhatIf` run kindles, reads and writes SchemaSmith's own tables and runs every procedure in preview mode, which writes `ChangeAudit` and, on MySQL and MariaDB, `StatusMessages`. Only your objects are left unchanged; under a reader account a preview fails at kindling whenever the helpers need installing or refreshing.

**The reduced profile.** A deploy with `KindleTheForge`, `UpdateTables`, `DropTablesRemovedFromProduct` and `TrackRunOnceMigrations` off runs only your scripts and the reads above; the [Datafix Role Grants](datafix-role-grants.md) reference gives a per-engine grant set for it. With `TrackRunOnceMigrations` on, add `SELECT`, `INSERT` and `DELETE` on `CompletedMigrationScripts` (and `USAGE` on the schema on PostgreSQL); a deploy that also runs object scripts writes `ScriptStamp`, and an account that cannot is told once and continues.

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
| **DomainTypeQuench**, **EnumTypeQuench**, **SequenceQuench** | Declared domain types, enum types (value-list edits included) and sequences, deployed before the tables that use them. |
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

Those five identity columns -- `ProductName`, `QuenchSlot`, `ScriptPath`, `template_name`, and `schema_name` -- are what make a tracking row unique, so the same script is recorded separately per template and per tenant schema. SQL Server and PostgreSQL enforce them as the primary key. MySQL and MariaDB carry an auto-increment `Id` primary key instead and enforce the same five columns as a unique index, with prefix lengths on the three longest.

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

### Forcing re-execution

To force a tracked script to run again, either delete the corresponding row from the migration tracking table in the target database (named per engine as above), or rename the script file (tracking is by path, so a renamed script is treated as new).

### When the record cannot be read or written

The run-once record is only as good as the deploy login's access to it, so SchemaQuench treats a problem with the table as a reason to stop rather than a reason to guess:

- **Cannot read the record.** Before a tracked slot runs, SchemaQuench reads which of its scripts are already recorded. On PostgreSQL, MySQL and MariaDB, only an absent table reads as "nothing has run yet" -- a database that was never kindled, because kindling is switched off. Any other failure, such as a login with no `SELECT` on the table, stops the run before the slot, worded here as MySQL and MariaDB name the table: `Cannot read which Before scripts have already run from SchemaSmith_CompletedMigrationScripts. Nothing in the slot was run, because a run-once script would run again.` On SQL Server, where a denied `SELECT` arrives as a message rather than an error, the login's `SELECT` and `INSERT` rights on the table are checked first, and a login without both is stopped before the slot the same way: `Cannot read or record which Before scripts have already run: the deploy login has no SELECT and INSERT on SchemaSmith.CompletedMigrationScripts. Nothing in the slot was run, because a run-once script would run again.`
- **Applied, not recorded.** A script that ran but whose row could not be inserted is reported as failed -- `The script applied, but could not be recorded as run, so the next deploy would run it again` -- and the run fails, so the problem is fixed before a second deploy repeats the script. A duplicate row is not an error.

The grants that satisfy both are `SELECT`, `INSERT` and `DELETE` on the tracking table (plus `USAGE` on the `SchemaSmith` schema on PostgreSQL); the [Datafix Role Grants](datafix-role-grants.md) reference shows them per engine for a least-privilege deploy account.

---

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

**What is recorded.** After an `Objects` or `AfterTablesObjects` script applies, SchemaQuench stores two hashes in the `SchemaSmith.ScriptStamp` table on the target database (`SchemaSmith_ScriptStamp` on MySQL and MariaDB), keyed by product, template and the script's path within the package: a hash of the script text, and a hash of the engine's own rendering of the object the script created (`sys.sql_modules` on SQL Server; `pg_get_viewdef`, `pg_get_functiondef` and `pg_get_triggerdef` on PostgreSQL; `SHOW CREATE` on MySQL and MariaDB -- with a trigger's enabled state and a module's `sql_mode` included where the engine keeps them apart). A script is stamped only when it comes from a folder declared with an `ObjectType` and contains exactly one `CREATE` of a view, function, procedure, trigger or event, so the rendering is of the object it declares; any other script runs every time, as before.

**When a script runs again.** On the next quench the script is skipped only when both hashes still match: the text is as it was, *and* the server still renders the object as the last run left it. Edit the script and it runs. Change the object by hand on the server -- an `ALTER`, a disabled trigger, a dropped and recreated view -- and the rendering no longer matches, so the script runs and puts the declared definition back. Drop the object and it runs. A skipped script is logged as `Unchanged, not re-run`, recorded as `unchanged` in the change audit, and counted as `Unchanged (object scripts)` in the deployment summary, separately from the scripts that ran.

**What is never skipped.** A script whose name ends in `[ALWAYS]` runs on every quench, as it always has, and so does a script carrying a `-- SchemaSmith: AlwaysRun` comment anywhere in its text -- the opt-out for a script with side effects whose object may well be unchanged. A script from a folder declared without an `ObjectType` (a custom folder) is never stamped. `RunScriptsTwice` runs every script twice, as before: it exists to prove scripts re-run cleanly, which a skipped script cannot. A script is stamped only when it creates exactly one view, function, procedure, trigger or (on MySQL and MariaDB) event; a `CREATE` inside a comment or a string literal does not count, so a header comment showing how to schedule a procedure is harmless. Scripts in the sequential slots (`Before`, `BetweenTablesAndKeys`, `AfterTablesScripts`, `After`) are migration scripts and keep their own run-once tracking. A WhatIf run reads the stamps and reports a script it would skip as `SKIP (unchanged)`, but records nothing; a script that uses query tokens is always previewed as would-apply, because WhatIf does not resolve the tokens and so cannot compare the text. Set `Target:SkipUnchangedObjects` to `false` to run every object script on every deployment; while it is off nothing is stamped, so the first deploy after turning it back on runs everything once. A stamp that cannot be written -- a login without rights on the table -- is logged once and the deploy continues; the scripts simply run again next time.

> **A module the engine rewrites is still unchanged.** The rendering is compared only with the engine's own earlier rendering of the same object, never with the script text, so an engine that reformats a body, expands a `*` or re-quotes identifiers does not cause a re-run. Only a rendering that differs from the one recorded after the script last applied does.

## Preserved Permissions

Some changes can only be made by replacing an object: a table whose declared shape needs a rebuild is replaced under its own name, and an indexed view or materialized view whose definition changed is dropped and created again. The replacement is built from the package, and the package does not declare who may read the table or what its columns are documented as -- so everything of that kind used to be gone after the deploy, with a successful exit code.

**What is carried.** Before the drop or the swap SchemaQuench captures what sits on the object and is not in the package, and puts it back once the replacement exists:

| Engine | Carried across |
|---|---|
| SQL Server | `GRANT` and `DENY` on the object and its columns, `WITH GRANT OPTION`, an owner set on the object (`ALTER AUTHORIZATION`), and extended properties on the object and its columns |
| PostgreSQL | the ACL on the relation or routine and on each column, the owner, and `COMMENT ON` the object and its columns |
| MySQL, MariaDB | the grants on a procedure or function |

MySQL and MariaDB key a table's grants by name, so a rebuilt table keeps them without help; only a routine's grants are lost by a `DROP`, and only those are captured.

**Where it applies.** Around a table rebuild, around the drop and re-create of an indexed view (SQL Server) and a materialized view (PostgreSQL), around a module dropped so a change can apply and then re-created from the package -- a schema-bound view or function blocking a column change ([`DropSchemaBoundDependents`](configuration.md#dropschemabounddependents)) or a changed function (SQL Server), and a view, materialized view or SQL-standard routine over a column whose type changes (PostgreSQL) -- and around any object script that drops its own procedure, function or view before creating it -- the `DROP PROCEDURE IF EXISTS ... CREATE PROCEDURE` form that MySQL and MariaDB require, or the same shape on another engine. A script that alters in place (`CREATE OR ALTER`, `CREATE OR REPLACE`) loses nothing and needs nothing.

**What you see.** The log names the object as its permissions are put back, and the run manifest records a `reapplied` row for it. Under `WhatIf` the statements are printed and the manifest records `wouldReapply` instead.

**Limits.** An extended property value is written back as text. A MySQL or MariaDB deploy user that cannot read `mysql.procs_priv` cannot see a routine's grants; the run says so and the deploy continues without them.

---

## Column Changes

Changing a column that already holds data is where a declarative deploy earns its keep, and where the engines differ most. Some changes the engine makes in place; some SchemaQuench can only make by replacing the column or the table; a few it refuses, because the only way through would lose something it cannot put back. The tables below say, per engine, which path each change takes and what comes down and goes back up around it. A rebuild of the whole table is a separate decision, off by default, documented under [RebuildPolicy](configuration.md#rebuildpolicy); the online forms of these statements are under [OnlineApply](configuration.md#onlineapply).

### SQL Server

| Change | Path | Taken down and put back |
|---|---|---|
| Type, length, precision, scale, nullability, collation, sparse | In place: `ALTER TABLE … ALTER COLUMN` | Indexes, full-text indexes, statistics, foreign keys, defaults and check constraints over the column are dropped first and created again by the index, constraint and foreign-key passes of the same run. A CDC capture instance is not rotated: SQL Server carries an in-place change into the change table. |
| `NOT FOR REPLICATION`, `ROWGUIDCOL`, a dynamic data mask | In place, each as its own `ALTER COLUMN`: an option coming off is taken off before any definition change (a mask needs no statement then, since the definition change drops it), and one going on is added after it | Indexes and constraints over the column stay in place, and CDC is not rotated. A `ROWGUIDCOL` is taken off before a definition change and put back after; a mask the package keeps is re-added after one. A mask change also drops and re-creates a computed column that reads the column, as in the computed-column row below, and counts as a column change under [Schema-Bound Dependents](#schema-bound-dependents). |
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
| Type, nullability, default, collation, storage, compression, identity options | In place: `ALTER TABLE … ALTER COLUMN` -- a type with `SET DATA TYPE` and no `USING` clause, so the engine's own assignment cast converts the rows; a collation change goes through the same `SET DATA TYPE` | For a type change: views, SQL-standard routines (`BEGIN ATOMIC`, PostgreSQL 14) and materialized views that read the column are dropped and re-created by their scripts and passes; a row-level security policy over it is dropped and created again from the package's declaration of it; a trigger whose `WHEN` or `UPDATE OF` names the column and a publication with a row filter or column list over it (PostgreSQL 15) are scripted from the catalog, dropped and re-created in the same step. Indexes, foreign keys, check constraints, exclude constraints and statistics over the column that the package modifies are dropped and created again later in the run, and ones it removes are dropped by absence. A replica identity index is released ahead of a nullability change when the package moves the replica identity off it. |
| Generated expression | Drop and re-add the column below PostgreSQL 17; `SET EXPRESSION` in place on 17 and later | -- |
| Type of a generated column | Drop and re-add the column | -- |
| `STORED` to `VIRTUAL` or back (PostgreSQL 18) | Drop and re-add the column | -- |
| Plain column becoming generated | Drop and re-add the column | -- |
| Generated column becoming plain | A `STORED` column: `DROP EXPRESSION`, values kept (PostgreSQL 13 and later); below 13 the column is dropped and re-added empty, reported through the [unsupported-feature policy](#version-adaptive-code-generation). A `VIRTUAL` column (PostgreSQL 18) is dropped and re-added empty | -- |
| A generated column that reads a changing column | Dropped, re-added by the index pass | -- |
| Renamed (`OldName`) | `ALTER TABLE … RENAME COLUMN`, before any other change | -- |
| Removed from the package | Dropped under `DropColumnsRemovedFromProduct` | -- |
| Column order | Only by a [rebuild](configuration.md#rebuildpolicy) | A rebuild is refused for a table in a publication, one that inherits or is inherited from, a partitioned one or a partition of one, and one whose table or column rename has not landed yet. |

> **Refused before the change:** a type change whose dependent the package does not declare -- a view, routine, materialized view or row-level security policy that could not be put back. The message names each one, and it fires before any of them is dropped or the column's type is changed. Earlier steps of the same run may already have applied, such as table and column renames and new tables and columns. For a type PostgreSQL will not cast on its own, the engine refuses the statement itself; see [Column Type Changes on PostgreSQL](#column-type-changes-on-postgresql) for the `Before`-script pattern that supplies the `USING` clause.

### MySQL and MariaDB

| Change | Path | Taken down and put back |
|---|---|---|
| Type, character set, collation, nullability, default, comment, `ON UPDATE`, invisibility, SRID | In place: `ALTER TABLE … MODIFY COLUMN`, one statement per table. Invisibility needs MySQL 8.0.23 or MariaDB 10.3, and SRID needs MySQL 8.0; where the engine lacks one -- MariaDB has no SRID attribute at any version -- it is left off and reported through the [unsupported-feature policy](#version-adaptive-code-generation) | For a type, character-set or collation change, the foreign keys on the column and the ones pointing at it are dropped first and created again by the foreign-key pass -- except a widening the engine makes with the key in place (a `VARCHAR` or `VARBINARY` made longer on the same side of 255 bytes): always on MySQL, and on MariaDB only before the releases that refuse any change to a key column (MDEV-31086). On the MariaDB versions affected by MDEV-35630, a type change on a column that follows a `STORED` generated column takes every foreign key on the table down and back. |
| Generated column added, removed or switched between `VIRTUAL` and `STORED` | Drop and re-add the column | The column comes back last in column order. A column that stops being generated comes back without its values. |
| Renamed (`OldName`) | `RENAME COLUMN` on MySQL 8.0 and MariaDB 10.5.2 and later, `CHANGE COLUMN` below them, before any other change | On MySQL a declared functional index (8.0.13 and later) that reads the column is dropped ahead of the rename and rebuilt over the new name, and a declared generated column that reads it is re-stated in the same statement. MariaDB carries both across a rename itself. |
| Removed from the package | Dropped under `DropColumnsRemovedFromProduct` | Foreign keys that reference it first. |
| Column order | A [rebuild](configuration.md#rebuildpolicy); or, when `OnOrderMismatch` asks for one and [OnlineApply](configuration.md#mysql-and-mariadb) is on, `MODIFY COLUMN … AFTER` in place instead -- except a table with a generated column, which is still rebuilt, and a system-versioned table (MariaDB) or one with an expression default below MySQL 8.0.13, which is not moved in place either and whose rebuild is refused (next column), so the deploy stops | A rebuild is refused for a partitioned table and one whose table or column rename has not landed yet, on both engines; on MariaDB for a system-versioned table or one with an application-time period (seen from MariaDB 11.4, where the catalog first reports periods); and on MySQL below 8.0.13 for a table with an expression default. |

On a system-versioned MariaDB table, MariaDB itself refuses a column change (error 4119) unless [`SystemVersioningAlterHistory`](configuration.md#systemversioningalterhistory) is `KEEP`, which lets the change through and rewrites the stored history to match.

> **Refused before the change:** a type, character-set or collation change under a foreign key the package does not declare -- another product's, or one made by hand -- which would be dropped and never put back; on MySQL, a rename blocked by a functional index or generated column the package does not declare; a `DataDirectory` move, which the engine cannot do in place; and on MariaDB, the removal of `IsSystemVersioned`, because `DROP SYSTEM VERSIONING` would purge the table's row history. Each names the object. The foreign-key refusal fires before any key is dropped and the rename refusal before any column is renamed; both run only on a live deploy, so WhatIf does not show them. The `DataDirectory` and `IsSystemVersioned` refusals fire under WhatIf too; the `IsSystemVersioned` one fires after the run's column changes, which a live deploy has already made by then. Earlier steps of the same run may already have applied, such as table and column renames and new tables and columns.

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

**A column under a schema-bound security policy.** A row-level security policy created `WITH (SCHEMABINDING = ON)` holds the columns its predicates pass, so changing one of them is refused the same way (SQL Server 2016 and later). The catalog describes a policy in full, so it does not need to be in the package: the deploy scripts it, drops it before the column changes, and creates it again right after with its predicates, state and `NOT FOR REPLICATION` setting. The manifest records it as `dropped` and `created`; under `WhatIf`, as `wouldDrop`.

---

## Column Type Changes on PostgreSQL

PostgreSQL will not change a column's type while a view, materialized view, SQL-standard routine (`BEGIN ATOMIC` or `RETURN`, PostgreSQL 14) or row-level security policy reads the column. SchemaQuench drops each of them before the change and puts it back in the same run: views and routines by their scripts, materialized views by the materialized-view pass, and policies by the table pass. Each is recorded as `dropped` in the manifest.

A dependent the package does not declare could not be put back, so the deploy stops before changing anything and the error names it. Add it to the package, or drop it in a `Before` script.

Two dependents need no declaring, because the catalog describes them in full: a trigger whose `WHEN` clause or `UPDATE OF` list reads the column, and a publication whose row filter or column list does (PostgreSQL 15). The deploy scripts each one, takes it down before the change and puts it back after it -- a trigger with its enabled state and comment -- and records both steps in the manifest.

**A type PostgreSQL will not cast on its own.** SchemaQuench changes a column's type with `SET DATA TYPE` and no `USING` clause, so PostgreSQL converts the existing values with its own assignment casts. Where none exists -- `text` to `integer`, `text` to `jsonb`, `integer` to `boolean` -- the deploy fails with `column "code" cannot be cast automatically to type integer`. Say how to convert in a template `Before` script, which runs before the table pass: change the column there with `USING`, and guard it so it does nothing once the column has its new type. The table pass then finds the column already declared and leaves it alone.

```sql
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns
             WHERE table_schema = 'public' AND table_name = 'orders' AND column_name = 'code' AND data_type = 'text') THEN
    ALTER TABLE public.orders ALTER COLUMN code TYPE integer USING trim(code)::integer;
  END IF;
END $$;
```

Declare the new type in the table's JSON as usual.

---

## Signed Modules

`ALTER` strips a SQL Server module's signatures, and the private key that made them cannot be read, so a signature cannot be scripted into a package. On SQL Server the deploy looks at a module's signatures (`sys.crypt_properties`) before its script runs, and after the change applies it signs the module again with every certificate or asymmetric key whose private key is encrypted by the database master key, which the server can use without a password. The manifest records that as `resigned` (`wouldResign` under `WhatIf`).

A key whose private key is absent or password-protected cannot be used that way. The change still applies, and the run warns by name that the module needs signing by hand. An unchanged module is never altered, so its signatures are never touched.

---

## Table Ownership

Dropping by absence is only safe if SchemaQuench knows which tables are its to drop. A database holds tables from more than one product, tables a DBA made by hand and tables another tool manages, and "not in this package" describes all of them. So SchemaSmith marks what it deploys, and every by-absence drop, and every refusal to touch someone else's table, reads that mark. This is the model behind `DropTablesRemovedFromProduct`, `DropIndexesRemovedFromProduct`, `DropUnknownIndexes` and `PreventDrop`.

**Becoming owned.** On the first deploy that finds a declared table physically present, SchemaQuench marks it with the product's name -- on SQL Server as a `ProductName` extended property on the table; on PostgreSQL as a row in `SchemaSmith.ProductOwnership` naming the product, the template and the object; on MySQL and MariaDB as a row in `SchemaSmith_ProductOwnership` naming the product, the database and the object, with its template column left empty. The mark is written during the table work of that run, after the table exists, and refreshed on every run while the table is in the package; the sticky [`PreventDrop`](#preventdrop) marker lives beside it. A memory-optimized SQL Server table, which cannot carry extended properties, is recorded in `SchemaSmith.ProductOwnership` instead. Indexes are marked the same way, and by declaration rather than by who built them: every index the package declares carries the mark once it exists, whether this run created it or found it already in place. On SQL Server an index on a memory-optimized table carries none. An index on a declared table that the package does not declare, and that carries no mark, is unknown.

**Another owner's table.** Before the table step creates or renames anything, it reads the owner of every table the package declares -- under its new name, or under its `OldName` when the rename has not happened yet -- and refuses the deploy if any owner is a different product. On SQL Server and PostgreSQL the refusal reads:

```
One or more tables in this quench are already owned by another product
```

preceded by one line per table: `Table [dbo].[Orders] owned by different product. [Billing]` on SQL Server, and on PostgreSQL the same line with the deploying product added, `Table public.orders owned by different product. [Billing] <> [Shop]`. MySQL and MariaDB name one conflicting table instead: `Table orders is already owned by another product: Billing`. The refusal fires under `--WhatIf` too, and because it runs before the missing-table step, the table step of a refused deploy has renamed, added and dropped nothing. Steps that run ahead of it, such as Setup scripts and object scripts, have already run on a live deploy. To hand a table from one product to another, change its mark on purpose -- the extended property or the ownership row -- with a migration script.

**What reads the mark.**

| Control | What it looks at |
|---|---|
| `DropTablesRemovedFromProduct` | A table this product owns that no template of the product declares in that database. A table owned by another product, or by nobody, is never a candidate. |
| `DropIndexesRemovedFromProduct` | An index this product owns, on a declared table, that the package no longer declares. |
| [`DropUnknownIndexes`](configuration.md#dropunknownindexes) | An index on a declared table that the package does not declare and this product does not own -- one made by hand or by another tool. An index this product owns that the package removed is `DropIndexesRemovedFromProduct`'s, so a table that turns that off keeps it. Off by default, because nothing in the package could put it back. |
| [`PreventDrop`](#preventdrop) | The marker stored with the ownership mark, read even after the table has left the package. |
| [`ShouldApplyExpression`](#a-gate-that-turns-off-an-existing-object) | A gate that is false makes an owned object "not declared", and the controls above treat it as removed. |

Ownership is reconciled against the live catalog each run: a mark whose table is gone is pruned, and a table the [recyclebin hook](recyclebin.md) moves elsewhere loses its `ProductName` property on SQL Server so the recycled copy is not treated as the product's. **Shared databases.** Two templates of one product can deploy to the same database. A table belongs to the product while any of its templates declares it there, so a template drops a table by absence only when no template of the product declares it in that database. Moving a table from one template to another keeps its rows, and a run limited to some templates with `Target.Templates` leaves the other templates' tables alone. Before the first template deploys, SchemaQuench lists every template's databases (and a schema template's schemas) to know which templates share one; a template whose databases cannot be listed has its tables kept in every database. A template's drop pass looks at the product's tables in the schemas it declares tables in on SQL Server and PostgreSQL (a schema template: the schema it is deploying), and in its database on MySQL and MariaDB.

On PostgreSQL every ownership row names its template, materialized views' rows included, and each template prunes only its own rows; a table that moves to another template takes its rows, and its indexes' rows, with it on that template's next deploy. A materialized view is still judged by the template that owns it: moving one to another template drops it and creates it again, which re-runs its query. On MySQL and MariaDB the template column of a table or index row stays empty; a scheduled event's row records its template, but its drop by absence is per product and database.

---

## DropTablesRemovedFromProduct

When `DropTablesRemovedFromProduct` is `true` (the default), `ModifiedTableQuench` drops tables that:

- Exist in the target database.
- Aren't defined in any table JSON file in the schema package.
- Were previously managed by this product.

This keeps the database clean as tables are removed from the schema package over time.

**Three-tier cascade — environment → product → template.** The setting resolves across three tiers, evaluated in order from broadest to narrowest:

- **Environment** — `DropTablesRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropTablesRemovedFromProduct` environment variable). Controls all products deployed in that environment.
- **Product** — `DropTablesRemovedFromProduct` in `Product.json`. Controls a single product regardless of which environment it deploys to.
- **Template** — `DropTablesRemovedFromProduct` in `Template.json`. Controls a single template within a product.

**Explicit-false is sticky — environment guardrail.** A `false` set at any tier locks the effective value to `false` for all lower tiers. A `true` at a lower tier overrides an inherited `true` but can never override an ancestor's `false`. Absent (not set) means inherit from the tier above. This makes a higher-tier `false` a hard guardrail: an environment that sets `false` suppresses the drop pass regardless of what any product or template declares.

A `false` at either the environment or product level suppresses the drop pass for all templates in that product — so a package can declare "never auto-drop my tables" in its own `Product.json` without requiring every operator to configure the environment flag, and an environment can suppress all auto-drops globally without requiring every package to opt out.

**Environment guidance:**

- **CI and local dev** -- `true`. Catch product areas that reference tables you plan to remove.
- **Test/staging** -- `true`. Same rationale, but verify the drop is intentional before promoting to production.
- **Production** -- Often `false`. Dropping a table is a hard drop with no built-in recovery. Teams that need rollback-friendly deployments should leave this off in production. Instead, write specialized migration scripts to rename or archive the table for a retention period before the actual drop.

**The rollback-friendly removal pattern:**
1. Remove the table from your product definition.
2. Keep `DropTablesRemovedFromProduct: false` in the production config.
3. Write a migration script that renames or archives the table (or verifies no dependencies remain).
4. After the retention period, either enable the setting for one deployment or add an explicit DROP in a migration script.

For an alternative that keeps auto-drops on while still protecting data, see [Recyclebin -- Soft-Drop and Restore Hooks](recyclebin.md) (posture 2: drop-but-recoverable via the `SchemaSmith.CustomTableDrop` / `SchemaSmith.CustomTableRestore` hooks).

**Partitioned tables are never dropped by absence -- the run fails instead.** A partitioned table holds data spread across every partition, and no declaration can tell SchemaSmith that data is disposable. So a guard inspects each table selected for drop-by-absence and, on finding it partitioned, refuses to drop it and **fails the run closed** (exit code `2`) rather than proceeding. This applies however the table came to be partitioned -- one a DBA partitioned by hand and one SchemaSmith itself deployed from a declared `Partitioning` block (MySQL/MariaDB) or `PartitionScheme` / `PartitionColumn` (SQL Server) are equally protected. The failure names the table and tells you to drop it manually or mark it `PreventDrop`:

```
Partitioned table(s) skipped by drop-by-absence guard; drop manually or mark PreventDrop.
  Partitioned table removed from product, not dropped (data-loss guard): <table>
```

Partition detection is per engine: `sys.partitions` on SQL Server (heap or clustered index), a partitioned parent or an `ATTACH`ed child partition on PostgreSQL, and `INFORMATION_SCHEMA.PARTITIONS` on MySQL and MariaDB.

This is a safety net for the case where a partitioned table was never marked, not the primary mechanism. `PreventDrop` takes precedence and remains the intended way to protect a table from drop-by-absence: a table marked `PreventDrop` never reaches the guard at all -- the drop is skipped, the run succeeds, and the skip is recorded as `Table <name> removed from product but PreventDrop is set — skipping drop (protected)`.

---

## PreventDrop

Some tables you never want the deployment tool to drop -- not on a rollback, not when someone trims the package, not by accident. The `Drop…RemovedFromProduct` flags help while a table is still in the package, but they share a blind spot: they gate the by-absence drop pass, so they only "see" a table whose definition is still present. The moment you delete a table's `.json`, there's nothing left to carry a `false` -- and the table becomes a drop candidate. `PreventDrop` closes that gap. Set it on a table and SchemaSmith persists the intent *in the database itself*, so the protection outlives the table's own definition.

`PreventDrop` is a per-table boolean set in the table's `.json`, default `false`. When `true`, the table is never dropped by absence -- even after you remove it from the package entirely.

```json
{
  "Name": "[Orders]",
  "PreventDrop": true,
  "Columns": [ /* ... */ ]
}
```

**Sticky by design.** The protection is persisted in SchemaSmith's ownership tracking, so it survives the table leaving the package. On SQL Server it's a `PreventDrop` extended property stamped on the table; on PostgreSQL, MySQL, and MariaDB it's a `PreventDrop` column on the `ProductOwnership` tracking table. Each run, while the table is still in the package, SchemaSmith refreshes the marker to match the package value -- so the stored protection always tracks what your JSON declares.

**Removed, not dropped.** When a protected table is later removed from the package, SchemaSmith reads the persisted marker, logs that it's retaining the table, and skips the drop. Its inbound foreign keys -- constraints on *other* tables that reference the protected table -- are preserved too, so the table stays fully wired into the schema rather than left as an orphan.

**Not a cascade flag.** Unlike `DropTablesRemovedFromProduct` (an environment → product → template cascade that *suppresses* the drop pass), `PreventDrop` is a positive, per-table guard that lives with the table and persists in the database. The cascade flag answers "should this deployment run the drop pass at all?"; `PreventDrop` answers "should this specific table ever be a drop candidate?" -- and keeps answering it after the definition is gone.

### Un-protecting a table

Because the marker is sticky, clearing it is a deliberate, reviewed step -- you can't un-protect a table by simply deleting its JSON, since that's exactly the case the stickiness defends against. Two ways to remove protection:

1. **Refresh, then remove.** Set `PreventDrop: false` and re-deploy while the table is *still* in the package. That run refreshes the sticky marker to `false`. Now remove the table from the package on a later deployment and it drops normally.
2. **Drop via migration script.** Write a migration script that drops the table explicitly. Migration scripts run outside the drop-by-absence pass, so they aren't gated by `PreventDrop` at all.

> **Tip:** Reach for the refresh-then-remove path when you want the removal to flow through the normal declarative pipeline; reach for the migration script when you want the drop recorded as an explicit, reviewable step in the package.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB -- the persistence mechanism differs per engine, but the contract is the same everywhere.

> **Note:** Ownership is reconciled against the live catalog on every run. If a protected table is dropped out-of-band -- by a migration script, a DBA, or a manual change -- SchemaSmith prunes its ownership record (including the sticky marker) because the table no longer exists in the catalog. No stale protection lingers to confuse a future deployment; the marker only ever protects a table that's actually there.

### Environment-level protection — the `PreventDrop` setting

Per-table `PreventDrop` protects tables you name one at a time. Sometimes you want the opposite default: an entire environment where the deployment tool is simply not allowed to remove anything by omission -- production, a shared staging fleet, any target where an accidental drop is unacceptable. The **environment-level `PreventDrop`** setting is that blanket guardrail.

Set `PreventDrop: true` in `SchemaQuench.settings.json` (or the `SmithySettings_PreventDrop` environment variable) and, for the whole run, SchemaQuench suppresses *every* drop-by-absence pass -- tables, columns, foreign keys, check and exclude constraints, statistics, product-owned indexes, unknown out-of-band indexes, application-time periods (MariaDB) and scheduled events -- and none of those passes drops anything for being absent from the product, regardless of what any package, template, or table declares. It is off by default.

```json
{
  "PreventDrop": true
}
```

**It doesn't drop -- it doesn't explode.** A protected run still completes normally (exit code `0`). SchemaQuench applies every additive and modifying change as usual, skips the drops, and logs each table, column, foreign-key, constraint, statistic, index and period drop it withheld, recording them in the deployment summary under a `preventDrop` manifest -- so you get a precise list of what was *not* removed (`objectType` + `objectName`) without the run failing. The scheduled-event drop pass is simply off under protection, so an event is not listed. Read the manifest to see whether a package genuinely intends those removals; if it does, deploy that package to an unprotected environment, or clear protection deliberately.

**Transient drops are untouched.** Protection suppresses only removal *by absence*. An object that is still declared but has to be dropped and recreated to apply a change -- modifying an index or a constraint, dropping an index to alter the column it covers and putting it back (SQL Server), recreating a computed column whose expression changed (SQL Server) or a generated column whose expression changed (PostgreSQL before 17) -- reconciles exactly as it always does. Those drops are part of applying your declared schema, not removing something you left out, so protected mode never blocks them.

**How it relates to the other controls.** Three layers, narrowest-winning intent:

- **`Drop…RemovedFromProduct` cascade** — per-object-type, four-tier (environment → product → template → table). Fine-grained: "should *this kind* of by-absence drop run *here*?"
- **Per-table `PreventDrop`** — a sticky, persisted guard on *one named table*, surviving its removal from the package.
- **Environment `PreventDrop`** — a whole-run blanket: "for this deployment, don't remove *anything* by absence." The simplest possible answer when the rule is "this environment never drops."

They compose. The environment switch is the outermost guarantee; the cascade and per-table guards still apply beneath it for environments that aren't fully locked down.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB.

---

## DropColumnsRemovedFromProduct

When you remove a column from a table JSON file, SchemaQuench needs to know what to do with the column that's already in the database. `DropColumnsRemovedFromProduct` is `true` by default — columns absent from the schema package are dropped, keeping the deployed database in sync with the product definition. Set it to `false` when that drop is unsafe: a production column that other systems still read, a column you want to retire gradually with a migration script rather than a hard drop, or any environment where you want human review before structural column removal happens.

Before this setting existed, the only way to suppress column-drop-by-absence was to disable the entire table-update phase (`UpdateTables: false`), which also prevents column additions, type changes, and everything else the table quench does. `DropColumnsRemovedFromProduct` gives you a narrower knob.

**Four-tier cascade — environment → product → template → table.** The setting resolves across four tiers, evaluated in order from broadest to narrowest:

- **Environment** — `DropColumnsRemovedFromProduct` in `SchemaQuench.settings.json` (or `SmithySettings_DropColumnsRemovedFromProduct` environment variable). Controls all products deployed in that environment.
- **Product** — `DropColumnsRemovedFromProduct` in `Product.json`. Controls a single product regardless of which environment it deploys to.
- **Template** — `DropColumnsRemovedFromProduct` in `Template.json`. Controls a single template within a product.
- **Table** — `DropColumnsRemovedFromProduct` in a table's `.json` file. Protects the columns of that one table only.

The table tier introduces a per-table tightening option that `DropTablesRemovedFromProduct` (which has no table-level equivalent) does not have. A table can set its own `false` to protect its columns even when higher tiers permit drops. It cannot set `true` to re-enable a drop that a higher tier has suppressed — the table tier can only tighten, never loosen.

**Explicit-false is sticky — hard guardrail in any direction.** A `false` at any tier locks the effective value to `false` for all lower tiers. A `true` at a lower tier overrides an inherited `true` but can never override an ancestor's explicit `false`. Absent (not set) inherits from the tier above. An environment that sets `false` suppresses column drops for the entire deployment; a product that sets `false` protects its own columns regardless of environment; a table that sets `false` protects its own columns regardless of template and product.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB. The `DropColumnsRemovedFromProduct` column in the parsed-JSON temp tables lets the per-engine `ModifiedTableQuench` procedure apply the table-tier override alongside the resolved env/product/template value — both must permit the drop before SchemaQuench removes a column.

**Environment guidance:**

- **CI and local dev** -- `true`. Detect and exercise column removals alongside the rest of schema reconciliation.
- **Test/staging** -- `true`. Same rationale — staging should mirror production intent, including column drops.
- **Production** -- Consider `false` at the environment level for teams that prefer explicit migration scripts to govern column removal. Dropping a column is a hard, data-losing operation and may break dependent queries or code that the deployment tool can't see.

**Practical example — promote one package across risk tiers.**

A common pattern: a single schema package moves through dev → staging → production. Column drops are welcome in dev and staging (reconciliation, fast feedback), but you want an explicit human step before they hit production:

```json
// SchemaQuench.settings.json (production environment)
{ "DropColumnsRemovedFromProduct": false }
```

Dev and staging settings files omit the key (default `true`). The same package deploys to all three environments; production preserves the columns until a migration script does the removal explicitly and intentionally.

**Protecting a single sensitive table.** When most tables should auto-drop columns but one carries data that must be retired carefully:

```json
// Tables/dbo.AuditLog.json
{
  "Name": "AuditLog",
  "DropColumnsRemovedFromProduct": false,
  ...
}
```

Dev and staging drop removed columns freely on all other tables; `AuditLog` columns are never auto-dropped regardless of environment or template settings.

**The rollback-friendly column removal pattern:**
1. Remove the column from the table JSON.
2. Keep `DropColumnsRemovedFromProduct: false` in the production config (or on the table).
3. Write a migration script that archives or clears the column's data, then issues the `ALTER TABLE … DROP COLUMN` explicitly.
4. Once the script has run in production, remove the table-level or environment-level override.

---

## DropForeignKeysRemovedFromProduct

When you remove a foreign key from a table's JSON, `DropForeignKeysRemovedFromProduct` controls whether SchemaQuench drops the constraint that's still in the database. It's `true` by default — foreign keys absent from the schema package are dropped, keeping the deployed database in sync. Set it `false` when an out-of-band foreign key must be preserved, or where you want human review before a constraint is removed.

It resolves across the same four tiers as [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct) — environment → product → template → table — with the same explicit-false-sticky semantics: a `false` at any tier is a hard guardrail, and a table can tighten to `false` to protect its own foreign keys but can never re-enable a higher-tier suppression.

**Only by-absence removal is gated.** A *modified* foreign key — one whose name still appears in the product but whose definition changed (columns, referenced table/columns, or `ON DELETE` / `ON UPDATE` action) — is always dropped and recreated so the new definition takes effect, regardless of this flag. The flag governs only the case where a foreign key has been removed from the product entirely.

**Cross-engine.** Identical behavior on SQL Server, PostgreSQL, MySQL, and MariaDB. On MySQL and MariaDB this flag also closes a gap: foreign-key cleanup previously required enabling `DropUnknownIndexes`, but is now governed solely by `DropForeignKeysRemovedFromProduct`, matching the other engines.

---

## DropCheckConstraintsRemovedFromProduct

When you remove a table-level CHECK constraint from a table's JSON, `DropCheckConstraintsRemovedFromProduct` controls whether SchemaQuench drops the constraint still in the database. It's `true` by default. Set it `false` to preserve an out-of-band check, or where you want review before a constraint is removed.

It resolves across the same four tiers as [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct) — environment → product → template → table — with the same explicit-false-sticky semantics: a table can tighten to `false` to protect its own check constraints but can never re-enable a higher-tier suppression.

**Table-level only; modified checks always reconcile.** This flag governs *table-level* checks (the `CheckConstraints` array). A column-level check — one driven by a column's `CheckExpression` — is reconciled by the column passes, not this flag. And only by-absence removal is gated: a check whose expression merely changed is always dropped and recreated so the new expression takes effect.

**Cross-engine — closes a normalization gap.** Previously only PostgreSQL dropped an orphaned table-level check by absence; SQL Server, MySQL, and MariaDB dropped a check only as a side effect of dropping its column, leaving a removed check in place. With this flag (default on), all four engines now reconcile orphaned table-level checks identically.

---

## DropExcludeConstraintsRemovedFromProduct

When you remove an EXCLUDE constraint from a table's JSON, `DropExcludeConstraintsRemovedFromProduct` controls whether SchemaQuench drops the constraint still in the database. It's `true` by default.

EXCLUDE constraints are a **PostgreSQL** feature, so this flag applies only to PostgreSQL — it is accepted but has no effect on SQL Server, MySQL, or MariaDB. It resolves across the same four tiers as [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct), with the same explicit-false-sticky semantics, and gates only by-absence removal: an exclude constraint whose definition merely changed is always dropped and recreated.

---

## DropStatisticsRemovedFromProduct

When you remove a statistics definition from a table's JSON, `DropStatisticsRemovedFromProduct` controls whether SchemaQuench drops the user-created statistics object still in the database. It's `true` by default.

It resolves across the same four tiers as [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct), with the same explicit-false-sticky semantics. Only by-absence removal is gated — a statistics object whose definition changed is always dropped and recreated — and **auto-created statistics are never touched**, only the named statistics your product defines.

**Cross-engine — closes a normalization gap.** Previously only PostgreSQL dropped an orphaned statistics object by absence; SQL Server dropped one only as a side effect of changing one of its columns. With this flag (default on), SQL Server and PostgreSQL now reconcile orphaned statistics identically. MySQL and MariaDB have no separate statistics objects, so the flag does not apply there.

---

## DropIndexesRemovedFromProduct

When you remove an index from a table's JSON, `DropIndexesRemovedFromProduct` controls whether SchemaQuench drops the **product-owned** index still in the database — an index SchemaSmith created and tracks. It's `true` by default.

This is distinct from [DropUnknownIndexes](configuration.md#dropunknownindexes): that flag targets *out-of-band* indexes SchemaSmith never created, while this one targets indexes SchemaSmith owns that have dropped out of the definition. It resolves across the same four tiers as [DropColumnsRemovedFromProduct](#dropcolumnsremovedfromproduct), with the same explicit-false-sticky semantics: a table can tighten to `false` to protect its own indexes but cannot re-enable a higher-tier suppression.

**Index types.** Applies to nonclustered/secondary indexes that SchemaSmith manages; a primary key is never dropped by this path. All four engines gate the removed-from-product drop directly through this flag — MySQL and MariaDB previously coupled it to `DropUnknownIndexes` (so a removed index survived unless that flag was on) and are now brought to parity with SQL Server and PostgreSQL: a product-owned index removed from the definition is dropped by default.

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

> **Note:** A folder's `ShouldApplyExpression` must return a number or boolean (or be a bare predicate). If it errors -- a SQL mistake, a missing function -- the deployment fails with a clear message naming the folder, rather than silently skipping it. A gate that quietly dropped schema folders would be the dangerous failure mode, so the engine fails closed.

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

> **Warning:** A declared component whose expression evaluates false is, for this deploy, not declared. The parse removes it from the working set before any comparison, so nothing downstream can tell it from a component deleted from the package: an existing table the product owns is dropped under `DropTablesRemovedFromProduct`, an existing column under `DropColumnsRemovedFromProduct`, and an index, foreign key, check constraint or statistic under its own `Drop…RemovedFromProduct` flag -- on MySQL and MariaDB the log line reads `Drop index not declared for this deploy`. A gate is a declaration about this target, not a pause. To keep an object on a target where its gate is false, set the matching `Drop…RemovedFromProduct` flag to `false` for that environment, or mark the table [`PreventDrop`](#preventdrop).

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

The sentinel may appear in any batch of a multi-batch script, not only at the top. When the sentinel fires, SchemaQuench stops processing the remaining batches. Earlier batches that already ran are committed -- the engine does not wrap the script in a transaction. The user owns the partial-work semantics.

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

A pipeline reads one number from SchemaQuench, so each code means one kind of outcome: done, done but not everything asked for, failed for a reason you can fix, a defect, or the logs could not be kept. This table is SchemaQuench's own; the shared table in the [Configuration Reference](configuration.md#exit-codes) covers every tool and the bare-run case.

| Code | Meaning |
|------|---------|
| 0 | Successful quench, or a passing `--TestConnection`, `--PreviewTargets` or `--Validate` (warnings alone from `--Validate` still exit `0`). All databases quenched, logs backed up. Also a run with no arguments on an install nobody has configured, which prints what to fill in and runs nothing. |
| 1 | Finished, but not everything the package declares is in place: a feature the target lacks was downgraded under `UnsupportedFeaturePolicy: warn`, and the deployment summary lists each one (`--ExitZeroOnDowngrade`, or the setting, makes that `0`). With `--ExitNonZeroOnWarning` (or the setting), also any run that would have exited `0` but logged a warning; the log then says so and lists them. |
| 2 | Failed for a reason you can fix. A command-line argument was not recognized (nothing runs); a required setting is missing (the product has no `Platform`); the package could not be loaded; a validation script, product script or version check failed, a target was refused or a `TemplateTargets` rule was broken; one or more database quenches failed, in continue mode or not; the connection to the target was lost mid-deploy; a `--TestConnection` / `--PreviewTargets` pre-flight found a connection error, version violation or required-template target miss; or a `--Validate` pass found an Error-severity finding. |
| 3 | Unhandled exception -- a defect in the tool. The exception is in both logs; please report it with them. |
| 4 | Unable to back up log files. The quench itself finished; check permissions and disk space in the log directory. |

---

## Table Data Delivery

Reference data doesn't have to live in a pile of hand-rolled `MERGE` scripts. Declare what each table looks like -- where its rows come from, how the merge should behave, which columns identify a row -- and SchemaQuench delivers the data in foreign-key order, resolving the tricky cases automatically.

Each table that participates in data delivery carries a `DataDelivery` block in its JSON. SchemaQuench walks every table JSON, keeps the ones that declare delivery, orders them by foreign key dependencies, and merges each one using the platform's preferred idiom. Tables without a `DataDelivery` block are left untouched.

See [Schema Packages -- DataDelivery](schema-packages.md#datadelivery) for the full property reference and examples.

**A deleting delivery refuses a cascading foreign key.** When a delivery whose `MergeType` deletes (`Insert/Update/Delete`) targets a table that another table references with `ON DELETE CASCADE`, data delivery for that database stops before any table is merged, because the deletes would cascade into the other table: `Table <table> uses MergeType=Insert/Update/Delete but is referenced by FK <name> on <child> with ON DELETE CASCADE.` Change the `MergeType` to `Insert/Update`, or remove the `CASCADE` rule.

### Gated deliveries and variants

A table's `DataDelivery` block can also be an array of independently-gated deliveries, each with its own `ShouldApplyExpression`. SchemaQuench evaluates every delivery's gate against each database and schema it delivers to, before any content file is read, and every delivery whose gate passes applies -- not just the first match. A delivery whose gate evaluates false is logged as skipped and never touches the table; a delivery whose gate expression itself errors aborts the deployment (fail-closed), the same way a folder-level gate does.

A delivery's gate resolves only [`{{ServerMajorVersion}}` and `{{CompatibilityLevel}}`](script-tokens.md#servermajorversion-and-compatibilitylevel) for version gating (see [Gating on the target version](#gating-on-the-target-version) above), plus `{{SchemaName}}` inside a schema-template iteration -- not the product's script tokens, which a folder gate also receives. A dev/test-only delivery can therefore combine both in one gate -- `"{{CompatibilityLevel}} >= 130 AND DB_NAME() LIKE '%_dev'"` -- without hand-writing the version predicate.

Gate evaluation also runs under `WhatIfONLY`, so a dry run reports the same deliver-vs-skip decisions a real quench would make. The `Insert/Update/Delete` CASCADE-FK check (above) only considers deliveries whose gate is currently passing -- a `Delete` variant that's gated off this run can't abort the deployment over a CASCADE FK it will never execute.

See [Schema Packages -- Multiple Deliveries](schema-packages.md#multiple-deliveries) for the JSON shape, the three common gating patterns, and the delete-overlap warning for multi-delivery tables that mix `Insert/Update/Delete` with overlapping `MergeFilter`s.

### Two-pass FK-aware delivery

Foreign keys turn "load the data" into a graph problem. SchemaQuench solves it automatically:

1. **Pass 1** -- Tables whose required (NOT NULL) foreign keys all point to already-loaded tables are merged first. Nullable FK columns pointing to tables not yet delivered are **deferred** -- the initial merge inserts rows with those columns NULL so the load doesn't block on a constraint that references a row that doesn't exist yet.
2. **Pass 2** -- After every pass-1 table has been delivered, each deferred table's nullable FK columns are back-filled by re-merging the same data with only the deferred columns in play.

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

The chosen idiom varies per platform -- `MERGE` on SQL Server and on PostgreSQL 15 and later (an `UPDATE` plus an `INSERT ... WHERE NOT EXISTS` on an older PostgreSQL target), `INSERT ... ON DUPLICATE KEY UPDATE` plus a separate delete on MySQL and MariaDB -- but the `MergeType` you declare is the same contract everywhere.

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

Checkpoint files are named by product, template, server and database, not by run, so two runs at the same time that share those names write to the same files. Only `--ResumeQuench` reads them, so that never changes what a run does -- but if you may need to resume one of two concurrent runs, give each its own `CheckpointDirectory`.

### Checkpoint scopes

Progress is recorded per database: one checkpoint file per `{product, template, server, database}` combination. A
resumed run enters every template again and each database continues from its own file. Product-level `Before` and
`After` scripts are not checkpointed, so a resumed run runs them again, as every deployment does.

| Step name | What it covers |
|---|---|
| `ValidateBaseline` | Baseline validation script. |
| `DomainTypeQuench` | PostgreSQL domain type deployment. |
| `EnumTypeQuench` | PostgreSQL enum type deployment. |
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

A checkpoint written by SchemaQuench 2.8 or earlier may have been left by a preview, which then recorded steps it never applied. Such a file is still honoured, so a resume across the upgrade keeps its progress, but the resume warns once per database; if the file came from a preview, delete it and run without `--ResumeQuench`.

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

> **MySQL and MariaDB:** every DDL statement commits implicitly and cannot be rolled back, so a failed step leaves every statement before the failing one applied, and the procedures do not pretend otherwise. `RebuildTable` orders its work so the irreversible part is as short as possible: the shadow table is built and filled first (a failure strands only the shadow, which the next run refuses to overwrite and names), the swap is one atomic `RENAME TABLE`, and only then are the old table's keys dropped and the old table removed -- a failure there leaves the live table complete and a parked `…_SchemaSmithOld` copy holding the pre-rebuild rows. Data delivery and migration scripts are DML and commit per statement unless the script starts a transaction.

**What a failure leaves.** On every engine the result is a database somewhere between the old and the new declared state, with each completed statement -- or on PostgreSQL each completed step -- in place. The log carries the error message -- with the script's path when the failure is in one of your scripts -- and, with `WriteDebugSql` on, the path of the file holding the resolved SQL that was running, for your scripts and the generated steps that write one; see [Where errors are logged](error-codes-and-reporting.md#where-errors-are-logged) and the [Failure triage roll-up](error-codes-and-reporting.md#failure-triage-roll-up). Other databases in the same run continue or stop per [ContinueOnDatabaseFailure](#continueondatabasefailure) and [ContinueOnSchemaFailure](#continueonschemafailure).

**Recovery is a re-run.** Because every step compares the live state with the declared state, running the deploy again after the cause is fixed picks up where the failure left off: what applied is found in place and left alone, what did not is applied. [`--ResumeQuench`](#checkpoint-and-resume) does the same with less work, skipping the steps and scripts the failed run recorded as complete. What neither can do is undo a completed statement; for that, deploy the previous package, as the guide's [rollback chapter](../guide/08-rollback-and-recovery.md#a-platform-note-on-transactional-ddl) describes, with the same per-engine caveat about DDL that this section started from.

---

## Related Documentation

- [Configuration Reference](configuration.md) -- Shared configuration system, CLI switches, environment variables
- [Schema Packages Reference](schema-packages.md) -- Package structure, folder layout, execution order
- [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md) -- Full walkthrough of schema-per-tenant and database-per-tenant patterns
- [Custom Properties](custom-properties.md) -- The Extensions carrier and how it drives `ShouldApplyExpression`
- [Script Tokens Reference](script-tokens.md) -- Token replacement, advanced tags, automatic tokens
- [SchemaTongs Reference](schematongs.md) -- Extraction tool that creates schema packages
