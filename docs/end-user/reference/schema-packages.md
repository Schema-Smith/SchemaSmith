# Schema Packages Reference

A schema package is your database's source of truth -- the complete, version-controlled definition of what your databases should look like. Every tool in the SchemaSmith toolset revolves around this one structure: SchemaTongs casts packages from live databases, SchemaQuench quenches them onto target servers, and DataTongs adds reference data alongside your schema. The same package format works for **SQL Server**, **PostgreSQL**, **MySQL**, and **MariaDB** -- one shape, one workflow, four engines. Each package is bound to its declared platform, so the four package types stay distinct even where MySQL and MariaDB share an engine family.

This page is the reference for the package itself: its files, folders, settings and the order they run in. The [Table JSON Reference](table-json.md) covers the table format, and the [Declared Objects Reference](declared-objects.md) the other objects a package declares.

---

## Product.json

The `Product.json` file sits at the root of the schema package and is the top-level configuration -- the starting point for every deployment. Every package must have exactly one.

### Properties

| Property | Type | Default | Required | Description |
|---|---|---|---|---|
| `Name` | string | | Yes | Product name. Automatically added as a `{{ProductName}}` script token. Used for migration script tracking and version stamping. |
| `Platform` | string | | Yes | Target platform. Valid values: `"SqlServer"`, `"PostgreSQL"`, `"MySQL"`, `"MariaDb"`. Determines which platform adapter handles deployment, extraction, and the default folder set. |
| `ValidationScript` | string | | No | Recommended. SQL expression run on the server connection before any deployment work. Must return a truthy value or the quench aborts with `Invalid server for this product`. Omitted or blank, the check is skipped and the run proceeds; `--Validate` does not require it either. Supports token replacement. |
| `TemplateOrder` | string[] | `[]` | No | Ordered list of template directory names. Templates are quenched in this order. Each entry is the name of a folder directly under `Templates/`, matched without regard to case on every OS -- not a path: an entry with a path separator, `.` or `..`, a leading or trailing space, a trailing dot, or any of `< > : " \| ? *` is refused, as is one that matches no folder, by the deploy and by `--Validate`. A deploy also refuses a template listed twice. |
| `ScriptTokens` | object | `{}` | No | Key-value pairs for `{{TokenName}}` replacement in scripts and SQL properties. See the [Script Tokens Reference](script-tokens.md). |
| `BaselineValidationScript` | string | | No | SQL expression evaluated after server validation but before template processing. |
| `VersionStampScript` | string | | No | SQL executed once after all templates complete successfully. Typically records the release version on the server. It runs on the server's admin connection (`master` / `postgres` / `information_schema`), so name each table with its database. PostgreSQL has no cross-database statements: stamp from a template-level `VersionStampScript` there, or with a server-scoped statement such as `COMMENT ON DATABASE`, which needs the database's owner or a superuser. |
| `DropUnknownIndexes` | bool | `false` | No | When `true`, the table quench drops indexes on managed tables that aren't defined in the table JSON. |
| `MinimumVersion` | string | | No | Minimum target server version floor. Optional; omit to deploy against any version. If any resolved target is below the floor, SchemaQuench aborts before touching anything. See [Settings intent](#settings-intent) below. |
| `CheckConstraintStyle` | string | `"ColumnLevel"` | No | Controls how SchemaTongs writes check constraints during extraction: `"ColumnLevel"` (inline `CheckExpression` on the column) or `"TableLevel"` (named constraints in the `CheckConstraints` array). SQL Server and PostgreSQL only -- MySQL always extracts table-level, and on MariaDB a check named after its column is extracted as that column's `CheckExpression` whatever this says (see [Check Constraints](table-json.md#check-constraints)). |
| `ScriptFolders` | array | `[]` | No | Optional product-level folder definitions. Used to add custom folder paths or assign secondary-server filtering. See [Custom Script Folders](#custom-script-folders). |
| `BranchNameFile` | string | `"{{repo_path}}/.git/HEAD"` | No | Recorded in the package for tools that display the current branch: the file whose first line names it. The command-line tools do not read this setting, and they define no `{{BranchName}}` or `{{repo_path}}` token for scripts. To use a branch name in a deployment, pass it as an ordinary [script token](script-tokens.md) override from your pipeline. |
| `BeforeBranchNameMask` | string | `"ref: refs/heads/"` | No | The prefix such a tool strips from the line in `BranchNameFile`. Not read by the command-line tools. |
| `AfterBranchNameMask` | string | `""` | No | The suffix such a tool strips after the prefix. Not read by the command-line tools. |
| `DropTablesRemovedFromProduct` | bool | `true` | No | Product tier of the [drop cascade](#drop-cascade) for tables SchemaSmith owns that the package no longer declares. See [DropTablesRemovedFromProduct](configuration.md#droptablesremovedfromproduct). |
| `DropColumnsRemovedFromProduct` | bool | omitted = inherit | No | Product tier of the [drop cascade](#drop-cascade) for columns of declared tables. See [DropColumnsRemovedFromProduct](configuration.md#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | omitted = inherit | No | Product tier for foreign keys. See [DropForeignKeysRemovedFromProduct](configuration.md#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | omitted = inherit | No | Product tier for check constraints. See [DropCheckConstraintsRemovedFromProduct](configuration.md#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | omitted = inherit | No | **PostgreSQL only.** Product tier for exclusion constraints. See [DropExcludeConstraintsRemovedFromProduct](configuration.md#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Product tier for statistics. See [DropStatisticsRemovedFromProduct](configuration.md#dropstatisticsremovedfromproduct). |
| `DropViewsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Product tier for indexed and materialized views. See [DropViewsRemovedFromProduct](configuration.md#dropviewsremovedfromproduct). |
| `DropIndexesRemovedFromProduct` | bool | omitted = inherit | No | Product tier for indexes the package once declared. See [DropIndexesRemovedFromProduct](configuration.md#dropindexesremovedfromproduct). |
| `DropSchemaBoundDependents` | bool | omitted = inherit | No | **SQL Server only.** Product tier of the same [cascade](#drop-cascade), off when no level declares it: a column change a `SCHEMABINDING` module blocks drops the module and lets the after-tables pass recreate it from the package. See [DropSchemaBoundDependents](configuration.md#dropschemabounddependents). |
| `PruneObsoleteMigrationTracking` | bool | omitted | No | `false` keeps the run-once record of a migration script the package does not carry, even when the [`PruneObsoleteMigrationTracking`](schemaquench.md#pruneobsoletemigrationtracking) setting is on. SchemaShears writes it into every patch. |
| `RebuildPolicy` | object | omitted = inherit | No | Product tier of the rebuild policy: `{ "Mode": "Never" / "Always" / "Threshold", "Threshold": n, "OnOrderMismatch": bool }`. Unlike the drop flags the levels do not combine -- the nearest level that declares a policy (table, template, product, environment) wins whole. See [RebuildPolicy](configuration.md#rebuildpolicy). |

### Settings intent

**Platform** -- The single most important property. Once set, every tool that touches the package routes through the platform's adapter: SchemaTongs uses the right system catalog queries, SchemaQuench uses the right DDL flavors, DataTongs uses the right merge syntax. The platform value is also what triggers the correct default folder set when a template doesn't override `ScriptFolders`.

**ValidationScript** -- Answers "am I deploying to the correct server?" This is a safety gate that prevents deploying to the wrong target, not a package validation check. Common patterns: verifying a database exists, checking for expected infrastructure, confirming the server version.

**BaselineValidationScript** -- Answers "is this environment at the expected state for this deployment?" Prevents accidental rollback -- if production is at v2.5 and someone runs the v2.3 package, the baseline check aborts before touching anything. Pair with `VersionStampScript`: the stamp records the version after deployment, the baseline checks for it before the next one.

**VersionStampScript** -- Executes after deployment completes. Script tokens are resolved first, so you can pass in values like `{{ReleaseVersion}}`. Single batch only -- no `GO` separators (SQL Server), no compound DO blocks (PostgreSQL) -- but a single statement, procedure call, or `CALL` is fine. Product-level runs once on the server connection; template-level runs per database.

**DropUnknownIndexes** -- Enforces index alignment, but only when you're ready. Default `false` for good reason: most teams adopting SchemaSmith inherit environments with years of index drift. Turn this on after capturing every needed index in your repository. See [the adoption approach](../guide/11-edge-cases.md#the-adoption-approach) in the guide for the phased rollout pattern.

**MinimumVersion** -- Declares the engine-version floor the product requires. Declare it when the product depends on DDL or behavior that a known-old engine version lacks, or when you want a clean abort rather than a partial deployment against an unsupported server. SchemaQuench detects the version of every resolved target before any deployment work begins. If any target is below the declared floor, the entire run aborts -- no partial deploy, no side effects -- and the diagnostic names each below-floor target with its detected version. SQL Server accepts a major version number (`16`) or a release year (`2022`, `2019`, `2017`, `2016`); PostgreSQL accepts a major number (`15`, `16`, `17`); MySQL accepts `major.minor` (`8.0`, `8.4`) or `major.minor.patch` (`8.0.30`); MariaDB accepts `major.minor` (`10.6`, `11.4`) or `major.minor.patch` (`10.6.4`). A patch is compared patch for patch. A pre-release suffix, such as PostgreSQL `18beta1`, reads as its leading number. An unparseable value is a configuration error that aborts at startup. If the target version cannot be determined, that is also a hard error -- SchemaSmith never deploys blind. See [SchemaQuench -- Engine Version Compatibility](engine-compatibility.md) for the full pre-flight behavior and supported engine floors.

### Drop cascade

A drop-by-absence flag is a decision about data loss, so SchemaSmith lets the people closest to each object make it: the eight `Drop…RemovedFromProduct` flags for tables, columns, foreign keys, check constraints, exclude constraints, statistics, indexes and views, `DropUnknownIndexes` and `DropSchemaBoundDependents` can be declared at up to four levels -- the environment's [settings](configuration.md#droptablesremovedfromproduct), `Product.json`, `Template.json` and, for the table-scoped flags, the table file itself. The levels combine the same way for each of them:

- A level that **omits** the flag changes nothing.
- A level that declares **`false`** turns the drop off for everything beneath it, and no lower level can turn it back on.
- A level that declares **`true`** turns it on, but only while no level above it has said `false`.
- The **table-level** override can only turn a drop off for that table; it never re-enables one a higher level disabled.

When no level declares one, the eight `Drop…RemovedFromProduct` flags are on and `DropUnknownIndexes` and `DropSchemaBoundDependents` are off. Two drop flags sit outside this cascade and are off unless set: `DropEventsRemovedFromProduct`, read only from the environment's settings, and MariaDB's `DropPeriodsRemovedFromProduct`, read from the environment's settings and the table file, where a table's own `true` or `false` replaces the environment's value for that table. With [`PreventDrop`](configuration.md#preventdrop) set in the environment, the eight flags, `DropUnknownIndexes`, `DropEventsRemovedFromProduct` and the environment's `DropPeriodsRemovedFromProduct` are forced off whatever the package says. `RebuildPolicy` does not cascade this way either: the nearest level that declares a policy wins whole, and a policy declared on a table does not pick up fields it omits from a higher level.

### Example (SQL Server, Northwind demo)

```json
{
  "Name": "Northwind",
  "Platform": "SqlServer",
  "ValidationScript": "SELECT CAST(1 AS BIT)",
  "TemplateOrder": [
    "Initialize",
    "Northwind"
  ],
  "ScriptTokens": {
    "NorthwindDb": "Northwind"
  }
}
```

### Example (PostgreSQL)

```json
{
  "Name": "Northwind",
  "Platform": "PostgreSQL",
  "ValidationScript": "SELECT 1",
  "TemplateOrder": ["Northwind"],
  "ScriptTokens": {
    "NorthwindDb": "northwind"
  }
}
```

### Example (MySQL)

```json
{
  "Name": "Northwind",
  "Platform": "MySQL",
  "ValidationScript": "SELECT 1",
  "TemplateOrder": ["Northwind"],
  "ScriptTokens": {
    "NorthwindDb": "northwind"
  }
}
```

### Notes

- `ProductName` is added automatically to `ScriptTokens` -- you don't need to define it.
- Script token values defined in `Product.json` can be overridden at runtime via the tool's settings file or environment variables in the `ScriptTokens` section.
- All script properties (`ValidationScript`, `BaselineValidationScript`, `VersionStampScript`) support `{{TokenName}}` replacement and the [advanced token tags](script-tokens.md#advanced-token-tags).

---

## Template.json

Each template directory under `Templates/` must contain a `Template.json` file. A template targets one or more databases identified by its `DatabaseIdentificationScript`.

### Properties

| Property | Type | Default | Required | Description |
|---|---|---|---|---|
| `Name` | string | | Yes | Template name. Automatically added as a `{{TemplateName}}` script token, and used in the log, in script tracking and in the cross-template `*_<TemplateName>` tokens. The folder is found from `TemplateOrder`, not from this value, and the two are not compared -- keep them the same so a log line and a folder name point at the same template. |
| `DatabaseIdentificationScript` | string | | No | SQL query that returns one or more database names. SchemaQuench reads the first column of each row. Supports token replacement. Omitted or blank, the template names no database: SchemaQuench logs `Template <name> has no DatabaseIdentificationScript, so it names no database to deploy to -- skipped.` and moves on to the next template. (On MySQL and MariaDB a legacy `SchemaIdentificationScript` is migrated into this field first.) |
| `IdentificationDatabase` | string | | No | Re-targets which database the `DatabaseIdentificationScript` runs against. Empty (the default) uses the platform init database. Point it at a control-plane registry database to enumerate a roster from a registry table. Token-resolvable. See [Template settings intent](#template-settings-intent). |
| `VersionStampScript` | string | | No | SQL executed per database after that database's quench completes successfully. |
| `UpdateFillFactor` | bool | `true` | No | When `true`, the table quench updates index fill factors to match the JSON definitions. OR'd with table-level and index-level `UpdateFillFactor` settings. |
| `CdcFilegroup` | string | | No | **SQL Server only.** The filegroup CDC change tables go on, for every `EnableCDC` table in this template that does not set its own `CdcFilegroup`. Unset leaves placement alone. See [Where change tables go](table-json.md#where-change-tables-go). |
| `CdcSupportsNetChanges` | bool | | No | **SQL Server only.** Whether capture instances support net changes, for every `EnableCDC` table in this template that does not set its own. Unset: off for a new table, SQL Server's default when CDC is turned on for an existing table, unchanged on rotation. See [Net changes](table-json.md#net-changes). |
| `IndexOnlyTableQuenches` | bool | `false` | No | When `true`, the table quench only manages indexes, statistics, XML/full-text indexes. Skips table creation, column changes, and foreign key management. A declared table that is not present on the target **fails the deploy**, unless its `ShouldApplyExpression` is false -- see [Template settings intent](#template-settings-intent) below. |
| `BaselineValidationScript` | string | | No | SQL validation executed per database before quenching that database. |
| `RequireAtLeastOneTarget` | bool | `true` | No | When `true`, deployment fails if discovery returns no targets -- zero matching databases for a regular template, or zero matching `(database, schema)` pairs for a schema template. Catches misconfigured identification scripts that silently skip an entire template. Replaces the prior `Required` field (renamed in v2.1). |
| `SkipIfReadOnly` | bool | `false` | No | When `true`, a read-only database is skipped -- with a log line naming the target and template -- instead of failing the quench. Enables Availability Group secondary handling on SQL Server and replica handling on other platforms. |
| `ScriptFolders` | array | `[]` | No | Optional list of `TemplateFolder` definitions. When empty, the platform's default folder set is used. When non-empty, this array fully replaces the defaults -- so include every folder you want active. See [Custom Script Folders](#custom-script-folders). |
| `ScriptTokens` | object | `{}` | No | Key-value pairs that override matching product-level tokens for this template. Template tokens take precedence over product tokens with the same key. |
| `SchemaIdentificationScript` | string | | No | **SQL Server / PostgreSQL:** query returning one column, N rows; each row is a schema name to iterate over — presence activates schema-template mode (see [Schema Templates](#schema-templates)). **MySQL:** has no in-database schema axis (a schema *is* a database), so schema templates don't apply; the field is instead accepted as a **deprecated backward-compat alias** for `DatabaseIdentificationScript` — on load its value migrates into `DatabaseIdentificationScript` (only when that is empty) and a deprecation warning advises renaming (`--Validate` reports it as [`SS-DEP-001`](validate.md#deprecated-aliases)). Use `DatabaseIdentificationScript` directly on MySQL. |
| `CreateSchemaIfMissing` | bool | `false` | No | Schema templates only. When `true`, the engine creates any discovered schema that doesn't yet exist before running that iteration. See [Schema Templates](#schema-templates). |
| `AllowParallel` | bool | `true` | No | Schema templates only. When `false`, iterations of this template run serially even when `MaxThreads` would allow more. See [Schema Templates](#schema-templates). |
| `ContinueOnSchemaFailure` | bool | `true` | No | Schema templates only. When `false`, the first failing iteration aborts all subsequent iterations for this template. See [Schema Templates](#schema-templates). |
| `ContinueOnDatabaseFailure` | bool | `true` | No | Regular templates only. When `false`, the first failing database iteration aborts all subsequent database iterations for this template. Ignored on schema templates -- failure isolation there is governed by `ContinueOnSchemaFailure`. See [Schema Templates](#schema-templates) for the schema-iteration analog and [SchemaQuench &mdash; ContinueOnDatabaseFailure](schemaquench.md#continueondatabasefailure) for the runtime behavior detail. |
| `ServerToQuench` | string | `"Primary"` | No | **SQL Server only.** `Primary`, `Secondary` or `Both`: which of the configured servers this template's databases are enumerated and deployed on when `Target:SecondaryServers` is set. PostgreSQL, MySQL and MariaDB templates always run on the primary. See [Secondary Servers](#secondary-servers). |
| `DropTablesRemovedFromProduct` | bool | omitted = inherit | No | Template tier of the [drop cascade](#drop-cascade). See [DropTablesRemovedFromProduct](configuration.md#droptablesremovedfromproduct). |
| `DropColumnsRemovedFromProduct` | bool | omitted = inherit | No | Template tier of the [drop cascade](#drop-cascade). See [DropColumnsRemovedFromProduct](configuration.md#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | omitted = inherit | No | Template tier. See [DropForeignKeysRemovedFromProduct](configuration.md#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | omitted = inherit | No | Template tier. See [DropCheckConstraintsRemovedFromProduct](configuration.md#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | omitted = inherit | No | **PostgreSQL only.** Template tier. See [DropExcludeConstraintsRemovedFromProduct](configuration.md#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Template tier. See [DropStatisticsRemovedFromProduct](configuration.md#dropstatisticsremovedfromproduct). |
| `DropViewsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Template tier. See [DropViewsRemovedFromProduct](configuration.md#dropviewsremovedfromproduct). |
| `DropIndexesRemovedFromProduct` | bool | omitted = inherit | No | Template tier. See [DropIndexesRemovedFromProduct](configuration.md#dropindexesremovedfromproduct). |
| `DropUnknownIndexes` | bool | omitted = inherit | No | Template tier of the [drop cascade](#drop-cascade) for indexes the package never declared. See [DropUnknownIndexes](configuration.md#dropunknownindexes). |
| `DropSchemaBoundDependents` | bool | omitted = inherit | No | **SQL Server only.** Template tier. See [DropSchemaBoundDependents](configuration.md#dropschemabounddependents). |
| `RebuildPolicy` | object | omitted = inherit | No | Template tier of the rebuild policy; the nearest declared policy wins whole. See [RebuildPolicy](configuration.md#rebuildpolicy). |

### Template settings intent

**UpdateFillFactor** -- Three levels (template, table, index) are OR'd together: if any level is true for a given index, its fill factor gets updated. Template defaults to `true` (enforce from the start for new products). For teams managing existing drift, set template-level to `false` and enable per-index or per-table as you verify alignment.

**RequireAtLeastOneTarget** -- A safety net for misconfigured `DatabaseIdentificationScript` (and `SchemaIdentificationScript`) queries. When discovery returns zero targets and `RequireAtLeastOneTarget` is `true` (the default), SchemaQuench aborts immediately rather than silently deploying nothing. Set to `false` only for templates that legitimately target zero databases (or zero `(database, schema)` pairs) in some environments. Either way, the product's other templates keep the tables such a template declares; see [Table Ownership](schemaquench.md#table-ownership).

**IdentificationDatabase** -- By default a template's `DatabaseIdentificationScript` runs against the platform init database (`master` / `postgres` / `information_schema`), which is right for catalog-convention discovery like `SELECT datname FROM pg_database WHERE datname LIKE 'tenant_%'`. But when your fleet roster lives in a **control-plane registry table** -- `FleetRegistry.dbo.Tenants` -- the discovery query has to run against that registry database, not the init database. Set `IdentificationDatabase` to the registry database and author the script against it:

```json
{
  "Name": "TenantBody",
  "DatabaseIdentificationScript": "SELECT db_name FROM dbo.Tenants WHERE active = 1",
  "IdentificationDatabase": "FleetRegistry"
}
```

The value is token-resolvable (`"IdentificationDatabase": "{{ControlDb}}"`), so a dev fleet can resolve it to `FleetRegistry_Dev` and production to `FleetRegistry_Prod` from the same package. The re-target is scoped to the enumeration query alone: database provisioning and existence checks still run against the init database, and `SchemaIdentificationScript` (schema discovery) is unaffected.

> **PostgreSQL:** this is the only way to read a registry table at enumeration time. A PostgreSQL connection is bound to a single database and cannot cross-database-query, so without `IdentificationDatabase` a registry-table roster is unreachable -- the init database (`postgres`) has no access to a table in another database.

**SkipIfReadOnly** -- Enables graceful handling of read-only replicas. On SQL Server, this is the Availability Group secondary handling. On PostgreSQL, MySQL, and MariaDB, the same flag covers logical/physical replicas exposed as databases. With `SkipIfReadOnly: true`, a read-only database is skipped -- logged, not silent, so an operator can see which targets were passed over -- and the deployment continues with the writable primaries. Read-only is detected per engine: `DATABASEPROPERTYEX(..., 'Updateability')` on SQL Server (which covers both an Availability Group readable secondary and a database explicitly `SET READ_ONLY`), `pg_is_in_recovery()` / `transaction_read_only` on PostgreSQL, and `@@read_only` on MySQL and MariaDB (MySQL additionally checks `@@super_read_only`). Independent of `RequireAtLeastOneTarget` -- the read-only target still counts as a discovered target, so a template can require at least one target while still skipping individual read-only databases within the result set.

**IndexOnlyTableQuenches** -- Lets you manage indexes on tables you don't own. Two primary use cases: different indexing on replicated databases (tuned for the consumer's workload, not the producer's), and adding indexes to third-party products where you can't modify the table structure. Scripted objects (procedures, views, functions) still deploy when this flag is on -- so you can deploy custom views and procedures alongside supplementary indexes. Index-only mode does not make a declared table optional: if a table in the template is not present on the target, the deploy **fails** rather than passing over it. To cover a vendor's optional modules from one package, put a [`ShouldApplyExpression`](#conditional-application) on each table so it is skipped deliberately where the module is not installed.

### Example (PostgreSQL)

```json
{
  "Name": "Northwind",
  "DatabaseIdentificationScript": "SELECT datname FROM pg_database WHERE datname = '{{NorthwindDb}}'",
  "UpdateFillFactor": true,
  "ScriptTokens": {}
}
```

---

## How Object Names Are Stored

Each engine stores names in a package the way that engine writes them, and it matters if you hand-edit a
file.

| Engine | Stored as | Example |
| --- | --- | --- |
| SQL Server | delimited, in square brackets | `"Name": "[Order Details]"` |
| MySQL / MariaDB | delimited, in backticks | ``"Name": "`Order Details`"`` |
| PostgreSQL | **bare**, with no delimiters | `"Name": "order_details"` |

### If a name contains its own delimiter character, double it

This is the engine's own rule, not a SchemaSmith invention — SQL Server's `QUOTENAME` and MySQL's own quoting
both work this way — and SchemaTongs writes it for you. It only needs your attention when you type a name
into a file by hand.

**A `]` inside a SQL Server name is written `]]`:**

| The object is really named | Write it as |
| --- | --- |
| `Total` | `[Total]` |
| `Total]` | `[Total]]]` |
| `a]b` | `[a]]b]` |
| `[x]` | `[[x]]]` |

**A backtick inside a MySQL or MariaDB name is written with two backticks** — a column really named
``a`b`` is written ``` `a``b` ```.

**PostgreSQL needs none of this**, because its names are stored bare: a column really named `a"b` is written
`a"b`, with nothing added and nothing doubled.

> **Get the doubling wrong and the change is silently skipped, not rejected.** A name that does not match
> what is deployed is read as a *different* object, so a rename finds nothing to rename: the new name is
> created as an empty object and the old one is left in place, no longer described by your package. If a
> later deploy runs with the matching `Drop…RemovedFromProduct` flag, it then removes that leftover object
> **and its rows**. Nothing errors along the way, because every step did exactly what it was asked to.
> If you are not certain, let SchemaTongs write the name: extract the object once and copy what it produced.

**The simplest advice is still to avoid these characters in names.** Nothing here is a limitation you have to
work around — it is what to do if you have inherited a schema that already uses them.

## Custom Script Folders

By default, every template uses the platform's standard folder layout (see [Default Folders](#default-folders) below). When you need to **add a folder** that isn't in the defaults, **rename a folder**, or **change which slot a folder runs in**, you declare your own `ScriptFolders` array on `Template.json`.

The array is an explicit replacement, not a merge. The moment you provide `ScriptFolders` with at least one entry, the defaults are skipped entirely -- so you should include every folder you want loaded.

### TemplateFolder properties

| Property | Type | Required | Description |
|---|---|---|---|
| `FolderPath` | string | Yes | Relative path under the template directory. Forward or back slashes both work. |
| `QuenchSlot` | string | Yes | Which execution slot the folder runs in. See [Quench Slot Reference](#quench-slot-reference) below for valid values. |
| `ObjectType` | string | No | When the folder contains programmable objects (functions, views, procedures, triggers, etc.), tag it with the corresponding object type so SchemaQuench can route it through the dependency-retry loop correctly. |
| `ShouldApplyExpression` | string | No | Optional SQL predicate evaluated against the target at deploy time (tokens resolved first): true deploys the folder, false skips it (logged), blank always deploys. See [Conditional Deployment](schemaquench.md#shouldapplyexpression-and-conditional-deployment). |

### Example -- adding a custom folder for an extra migration step

```json
{
  "Name": "Reporting",
  "DatabaseIdentificationScript": "SELECT [Name] FROM master.sys.databases WHERE [Name] = '{{ReportDB}}'",
  "ScriptFolders": [
    { "FolderPath": "Before Scripts", "QuenchSlot": "Before" },
    { "FolderPath": "Schemas", "QuenchSlot": "Objects", "ObjectType": "Schemas" },
    { "FolderPath": "Functions", "QuenchSlot": "Objects", "ObjectType": "Functions" },
    { "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" },
    { "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" },
    { "FolderPath": "BetweenTablesAndKeys", "QuenchSlot": "BetweenTablesAndKeys" },
    { "FolderPath": "AfterTables", "QuenchSlot": "AfterTablesScripts" },
    { "FolderPath": "Triggers", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Triggers" },
    { "FolderPath": "Table Data", "QuenchSlot": "TableData" },
    { "FolderPath": "After Scripts", "QuenchSlot": "After" }
  ]
}
```

In this example, the team kept the standard folders but added two extra slots (`BetweenTablesAndKeys`, `AfterTablesScripts`) that aren't part of the default set. They can write migration scripts that run after the table structure exists but before its indexes and foreign keys, or once the tables, indexes and triggers are in place but before table data and foreign keys, without writing any extra glue.

### Why this matters

Custom script folders are how you make the schema package fit *your* deployment lifecycle, not the other way around. Need a folder called `Permissions` that runs in the `After` slot? Done. Need to split your large `Procedures` directory into `Procedures/Public` and `Procedures/Internal` for code review? Done. Need an entirely new slot for your team's idempotent post-deploy data fixes? Drop a folder, point it at `After`, and you're done.

### Custom product-level folders

`Product.json` can also declare custom folders via its `ScriptFolders` array (the property name is the same as `Template.json`'s). The shape is similar but uses `ProductQuenchSlot` (`Before` or `After`) and supports a `ServerToQuench` setting that controls whether the folder runs on the primary, secondaries, or both. See [Secondary Servers](#secondary-servers) below. Product folders also accept a `ShouldApplyExpression`, evaluated per server against the admin connection -- see [Conditional Deployment](schemaquench.md#shouldapplyexpression-and-conditional-deployment).

---

## PostgreSQL Extensions

SchemaSmith has no `Extensions` property, and does not need one. An extension is database-scoped and is not part of any table, so it is deployed the same way schemas and collations are — as a **scripted object**, in a folder you declare.

Add the folder to the template and put one file per extension in it:

```json
{
  "Name": "Main",
  "ScriptFolders": [
    { "FolderPath": "Extensions", "QuenchSlot": "Objects" }
  ]
}
```

```sql
-- Templates/Main/Extensions/vector.sql
CREATE EXTENSION IF NOT EXISTS vector;
```

`QuenchSlot: Objects` runs the folder **before** the tables, which is what you want when a column's type comes from the extension — `vector`, `citext`, `hstore`, `postgis` all need the extension in place before the table that uses them is created.

> **Warning:** Object scripts run on **every** quench, so the script must be idempotent. `CREATE EXTENSION IF NOT EXISTS` is; a bare `CREATE EXTENSION` fails on the second deploy.

### What SchemaSmith will and will not do

- **Create it** when the script says so, on every target the template reaches.
- **Never remove it.** Scripted objects are not dropped by absence — that applies only to tables, their components, and indexed and materialized views. Deleting the file stops SchemaSmith creating the extension; it does not uninstall one that is already there. That is deliberate: `DROP EXTENSION` cascades into every column, index, and constraint that depends on its types, which is not something a package edit should be able to do.
- **Never upgrade it.** Pin a version with `CREATE EXTENSION … VERSION '1.2'` if you need one. `ALTER EXTENSION … UPDATE` runs migration scripts written by the extension's author, so it belongs in a migration script you control, not in a schema deploy.

### Privileges

`CREATE EXTENSION` usually needs superuser; PostgreSQL 13+ relaxes that to the database owner for *trusted* extensions. If the deploy user has neither, the script fails with PostgreSQL's own permission error — install the extension once as an administrator and the idempotent script becomes a no-op from then on.

## Default Folders

When `Template.json` does not declare its own `ScriptFolders`, SchemaSmith fills in a platform-specific default set. Each platform's defaults reflect the object types and lifecycle stages that platform actually supports.

### SQL Server default folders

| Folder | Quench Slot | Object Type |
|---|---|---|
| `Prerequisites/` | Objects | — |
| `Before Scripts/` | Before | — |
| `Schemas/` | Objects | Schemas |
| `DataTypes/` | Objects | DataTypes |
| `FullTextCatalogs/` | Objects | FullTextCatalogs |
| `FullTextStopLists/` | Objects | FullTextStopLists |
| `XMLSchemaCollections/` | Objects | XMLSchemaCollections |
| `Functions/` | Objects | Functions |
| `Views/` | Objects | Views |
| `Procedures/` | Objects | Procedures |
| `Sequences/` | Objects | Sequences |
| `Synonyms/` | Objects | Synonyms |
| `Triggers/` | AfterTablesObjects | Triggers |
| `DDLTriggers/` | AfterTablesObjects | DDLTriggers |
| `SchemaBound Views/` | AfterTablesObjects | SchemaBoundViews |
| `SchemaBound Functions/` | AfterTablesObjects | SchemaBoundFunctions |
| `SecurityPolicies/` | AfterTablesObjects | SecurityPolicies |
| `Table Data/` | TableData | — |
| `After Scripts/` | After | — |

**Prerequisites folder.** SchemaTongs writes what a package needs but does not model to `Prerequisites/`, such as the [Always Encrypted keys](table-json.md#always-encrypted-sql-server) its columns use and the partition functions and schemes its tables are stored on. Each script creates only what is missing and leaves what exists alone, so it is safe on every deploy. It runs in the Objects pass, which comes before table creation; the Before slot runs after it. SchemaTongs rewrites these scripts in full on every extraction. Their first line records a hash of the rest, and `--Validate` warns about a hand edit the next extraction would overwrite (`SS-GEN-001`). Delete that line to make a script your own. A template that lists its folders gets `Prerequisites` added, first, the first time SchemaTongs writes one. It is not part of a schema template, because what it creates belongs to the database.

> **Legacy fallback (SQL Server only):** If your existing package has `MigrationScripts/Before/`, `MigrationScripts/After/`, or a `TableData/` folder (no space) on disk, SchemaSmith will use them in place of `Before Scripts/`, `After Scripts/`, and `Table Data/` respectively. This keeps older packages working without a folder rename.

### PostgreSQL default folders

| Folder | Quench Slot | Object Type |
|---|---|---|
| `Before Scripts/` | Before | — |
| `Schemas/` | Objects | Schemas |
| `Domain Types/` | Objects | DomainTypes |
| `Enum Types/` | Objects | EnumTypes |
| `Composite Types/` | Objects | CompositeTypes |
| `Range Types/` | Objects | RangeTypes |
| `Collations/` | Objects | Collations |
| `Text Search Configurations/` | Objects | TextSearchConfigurations |
| `Functions/` | Objects | Functions |
| `Trigger Functions/` | Objects | TriggerFunctions |
| `Window Functions/` | Objects | WindowFunctions |
| `Aggregates/` | Objects | Aggregates |
| `Procedures/` | Objects | Procedures |
| `Sequences/` | Objects | Sequences |
| `Operators/` | Objects | Operators |
| `Casts/` | Objects | Casts |
| `Publications/` | Objects | Publications |
| `Rules/` | AfterTablesObjects | Rules |
| `Triggers/` | AfterTablesObjects | Triggers |
| `Views/` | AfterTablesObjects | Views |
| `Event Triggers/` | AfterTablesObjects | EventTriggers |
| `Table Data/` | TableData | — |
| `After Scripts/` | After | — |

### MySQL default folders

| Folder | Quench Slot | Object Type |
|---|---|---|
| `Before Scripts/` | Before | — |
| `Events/` | Objects | Events |
| `Functions/` | Objects | Functions |
| `Procedures/` | Objects | Procedures |
| `Triggers/` | AfterTablesObjects | Triggers |
| `Views/` | AfterTablesObjects | Views |
| `Table Data/` | TableData | — |
| `After Scripts/` | After | — |

### MariaDB default folders

| Folder | Quench Slot | Object Type |
|---|---|---|
| `Before Scripts/` | Before | — |
| `Events/` | Objects | Events |
| `Functions/` | Objects | Functions |
| `Procedures/` | Objects | Procedures |
| `Packages/` | Objects | Packages |
| `Sequences/` | Objects | Sequences |
| `Triggers/` | AfterTablesObjects | Triggers |
| `Views/` | AfterTablesObjects | Views |
| `Table Data/` | TableData | — |
| `After Scripts/` | After | — |

MariaDB has a native `SEQUENCE` object and so gets a `Sequences/` folder; MySQL has no equivalent at any version, which is why its default set has none -- a `Sequences/` folder in a MySQL package is not read, and is [warned about](#folders-nothing-reads). `Packages/` is MariaDB's too (10.3+), and a template declares it only once a package has been extracted into it.

Tables are always loaded from `Tables/` regardless of platform. SQL Server adds `Indexed Views/`; PostgreSQL adds `Materialized Views/`. These are not script folders -- they hold structured JSON object definitions, not `.sql` files.

---

## Quench Slot Reference

`TemplateQuenchSlot` controls when in the deployment lifecycle a folder's scripts run.

| Slot | Behavior |
|---|---|
| `Setup` | Database settings and options the rest of the template relies on, such as turning on CDC or Change Tracking. Runs before the first object and before any table is touched. Sequential, and **runs on every deploy** -- write each script to check before it changes anything. The first error stops the deploy. No default folder uses it. See [The Setup slot](schemaquench.md#the-setup-slot). |
| `Before` | One-time migration scripts that run after initial object creation and new table creation, but before table modifications. Use for data preparation that must happen before columns are altered or dropped. Sequential, tracked. |
| `Objects` | Database objects that may have cross-dependencies (schemas, types, catalogs, functions, views, procedures). The retry loop resolves creation order automatically. |
| `BetweenTablesAndKeys` | Migration scripts that need the table structure to exist but must run before foreign key constraints are enforced. Typical use: populating a new NOT NULL column before FKs block the data load. A changed key or constraint still has its [old form](schemaquench.md#moving-rows-the-old-key-refuses) here. Sequential, tracked. |
| `AfterTablesScripts` | Migration scripts that run once the tables and their indexes and constraints are in place and the `AfterTablesObjects` have had their first pass, but before table data and foreign keys. Sequential, tracked. |
| `AfterTablesObjects` | Triggers, DDL triggers, rules, and views that depend on the completed table structure. Deployed right after the tables, before `BetweenTablesAndKeys` scripts; an object that fails there is retried after `AfterTablesScripts`. Dependency retry loop. |
| `TableData` | Data population scripts (MERGE statements, INSERT/UPDATE seeds). Run after triggers are deployed but before foreign key constraints are applied. Dependency retry loop. |
| `After` | Final migration scripts. Run after all database objects and data are deployed. Sequential, tracked. |
| `None` | Parked. The folder is declared and its scripts are loaded and token-resolved, but no execution pass selects this slot, so nothing in it runs and nothing is tracked. A way to keep a folder in the package without deploying it. |

`ProductQuenchSlot` has three values:

| Slot | Behavior |
|---|---|
| `Before` | Product-level scripts that run before any template processing begins. Sequential, untracked (run every deployment). |
| `After` | Product-level scripts that run after all templates complete. Sequential, untracked. |
| `None` | Parked, as for the template slot: loaded, never run. |

### Execution behaviors

**Sequential, untracked** -- Product-level scripts run in alphabetical order on every deployment. They aren't recorded in any tracking table. Write these scripts to be idempotent.

**Sequential, tracked** -- Template-level migration scripts run in alphabetical order. Each script's completion is recorded in the `CompletedMigrationScripts` table and won't run again on subsequent quenches. A script is known by its path inside the template folder: rename or move it and it is a new script that runs, but a path changed only in case is still the same script, so it is not run again and its record takes the new spelling. Two scripts of one slot whose paths differ only in case need a database that keeps case apart; where the record cannot hold both, the deploy is refused with exit code `2` before anything is changed, even if the `ShouldApplyExpression` of one's folder is false. On MySQL and MariaDB the record tells paths apart by their first 200 characters, and the same refusal applies. A script whose file name ends in `[ALWAYS]` (uppercase, just before `.sql`) runs every time regardless of tracking; the marker anywhere else in the name is ignored, and the script runs once (`--Validate` warns about it).

**Dependency retry loop** -- All scripts in the slot are attempted. Scripts that fail due to unresolved dependencies are retried on the next iteration. The loop continues until all scripts succeed or no progress is made on an iteration. An `Objects` or `AfterTablesObjects` script that is unchanged since it last applied, and whose object nobody has changed on the server, is not re-run -- see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts).

---

## Secondary Servers

For **SQL Server** deployments targeting Availability Groups, SchemaQuench can quench to a primary plus one or more secondary servers in parallel, automatically routing each script folder to the right server based on its `ServerToQuench` setting.

Configure secondaries in `SchemaQuench.settings.json`:

```json
{
  "Target": {
    "Server": "primary-replica",
    "SecondaryServers": "secondary-1,secondary-2"
  }
}
```

Then declare `ServerToQuench` on your product-level folders:

```json
{
  "Name": "MyProduct",
  "Platform": "SqlServer",
  "ScriptFolders": [
    { "FolderPath": "Before Product",        "QuenchSlot": "Before", "ServerToQuench": "Both" },
    { "FolderPath": "Linked Server Setup",   "QuenchSlot": "Before", "ServerToQuench": "Primary" },
    { "FolderPath": "Local Cache Build",     "QuenchSlot": "After",  "ServerToQuench": "Secondary" }
  ]
}
```

`ServerToQuench` accepts `Primary`, `Secondary`, or `Both`. The default is `Primary`. Scripts in folders with `Both` (or scripts marked for the active server type) execute on every server in the list, in parallel. The CLI logs the per-server progress so you can see exactly what landed where. With no `SecondaryServers` configured, `Primary` and `Both` folders run on the primary and a `Secondary` folder runs nowhere: the log says it was skipped and why.

A SQL Server `Template.json` takes the same `ServerToQuench` key at the template level, choosing the servers its `DatabaseIdentificationScript` is run on and its databases deployed to: `Primary` (the default), `Secondary`, or `Both`. PostgreSQL, MySQL and MariaDB templates ignore it and always run on the primary.

> **Multi-platform note:** PostgreSQL, MySQL, and MariaDB deployments use a single connection only -- the secondary-server feature is SQL Server-specific because Availability Groups are a SQL Server concept.

---

## Server and Database Settings

A package can say how the servers and databases it deploys to should be configured, and SchemaQuench brings each target into line or reports how it differs. `ServerSettings.json` sits beside `Product.json` and describes the server; `DatabaseSettings.json` sits in a template folder and describes every database that template deploys to. Neither file is required. Without one, SchemaQuench reads no setting of that scope, needs no extra permission and adds nothing to the log or the [deployment summary](deployment-summary-report.md). A setting the file does not list is never read or changed. For how to use them -- one package per class of server, capturing a reference server -- see [Server and Database Settings](../guide/13-server-settings.md) in the guide.

```json
{
  "Settings": [
    { "Kind": "Configuration", "Name": "cost threshold for parallelism", "Value": "50", "Fix": true, "OnDrift": "Warn" },
    { "Kind": "Configuration", "Name": "max degree of parallelism", "Value": "8", "Fix": true, "OnDrift": "Error",
      "ShouldApplyExpression": "SELECT CASE WHEN @@SERVERNAME LIKE 'OLTP%' THEN 1 ELSE 0 END", "VariantName": "OLTP class" }
  ]
}
```

| Property | Required | Meaning |
|---|---|---|
| `Kind` | yes | The catalog the setting lives in (table below). A name alone is ambiguous: SQL Server's `MAXDOP` is both a server configuration and a database-scoped configuration. |
| `Name` | yes | The setting as the engine names it, matched without regard to case. |
| `Value` | yes | The value the setting should have, as a string. |
| `Fix` | yes | `true` changes a setting that differs; `false` only reports it. |
| `OnDrift` | yes | `Warn`, `Error` or `Ignore`: the level for whatever is still wrong once the deploy has done its part (policy table below). |
| `ShouldApplyExpression` | no | A query returning 1 when this declaration applies to the target, as for [conditional application](#conditional-application). |
| `VariantName` | no | The variant's name, echoed in the log. |

`Fix` and `OnDrift` are required so a policy is never assumed: a declaration without them is refused at load and reported by [`--Validate`](validate.md#server-and-database-settings). SchemaTongs writes both on every setting it captures.

| Engine | `ServerSettings.json` | `DatabaseSettings.json` |
|---|---|---|
| SQL Server | `Configuration` (`sys.configurations`, set with `sp_configure` and `RECONFIGURE`); `TraceFlag` (named by number, `ON` or `OFF`, global) | `Option` (an `ALTER DATABASE ... SET` keyword); `ScopedConfiguration` (`ALTER DATABASE SCOPED CONFIGURATION`, SQL Server 2016 and later) |
| PostgreSQL | `Parameter` (`ALTER SYSTEM`, then a configuration reload) | `Parameter` (`ALTER DATABASE ... SET`) |
| MySQL, MariaDB | `Variable` (`SET PERSIST` on MySQL 8.0 and later, `SET GLOBAL` otherwise) | `Option`: `CHARACTER SET` or `COLLATE` |

The SQL Server `Option` names SchemaQuench reads are `COMPATIBILITY_LEVEL`, `RECOVERY`, `READ_COMMITTED_SNAPSHOT`, `ALLOW_SNAPSHOT_ISOLATION`, `AUTO_CLOSE`, `AUTO_SHRINK`, `AUTO_CREATE_STATISTICS`, `AUTO_UPDATE_STATISTICS`, `AUTO_UPDATE_STATISTICS_ASYNC`, `PAGE_VERIFY`, `TRUSTWORTHY`, `PARAMETERIZATION`, `TARGET_RECOVERY_TIME` (in seconds), `DELAYED_DURABILITY`, `ANSI_NULLS`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`, `QUOTED_IDENTIFIER`, `NUMERIC_ROUNDABORT` and `ACCELERATED_DATABASE_RECOVERY` (2019 and later). Another option is reported as one that cannot be fixed; set it in a [`Setup`](#quench-slot-reference) script instead. A PostgreSQL parameter that only a server restart can change (`postmaster`) cannot be set per database, and is reported so.

**Spellings compare.** Each kind compares the engine's way, so a different spelling of the same value is not drift: `ON`, `1`, `true` and `yes` are one value, numbers compare as numbers, and keywords ignore case. A PostgreSQL value with a unit is converted using the parameter's own unit, so `128MB` matches `16384` for a parameter counted in 8 kB pages. A SQL Server `Option` or `ScopedConfiguration` value must be a keyword or a number; anything else is refused rather than sent.

**Variants.** Two or more declarations of one `Kind` and `Name`, each gated by a `ShouldApplyExpression`, let one package serve several classes of server. A target where none applies leaves the setting unmanaged; one where two apply stops the step, naming both variants. An ungated duplicate is `--Validate` error `SS-SET-003`.

**Not per schema.** A database setting runs once per database, so a schema template with `DatabaseSettings.json` is refused; put the file in a regular template that targets the same databases.

### What the policy does

| `Fix`, `OnDrift` | Differs, not fixed | Fixed and in effect | Set, waiting for a restart | Fix failed, or cannot be fixed here |
|---|---|---|---|---|
| `false`, `Warn` | warning | -- | warning | -- |
| `false`, `Error` | **error**, and the step stops before changing anything | -- | **error**, and the step stops before changing anything | -- |
| `false`, `Ignore` | info | -- | info | -- |
| `true`, `Warn` | -- | info | warning | warning |
| `true`, `Error` | -- | info | **error**, and the deploy stops after the step | **error**, and the deploy stops after the step |
| `true`, `Ignore` | -- | info | info | info |

A setting that matches is silent. A fix that takes effect now but is lost at the next restart -- `SET GLOBAL` on MySQL 5.7 and MariaDB, a SQL Server trace flag -- is a fix with a warning under every policy that fixes; the next deploy after a restart finds the drift and fixes it again. A trace flag's warning says to add `-T<n>` to the server's startup parameters to keep it.

**Waiting for a restart.** A value that is set and not yet running is graded by `OnDrift` on every deploy until the restart, so under `Error` each of them stops; it is not sent again. SQL Server reports a change as waiting when the option is not dynamic and its configured value differs from the value in use; PostgreSQL reports it in `pg_settings.pending_restart`; on MySQL 8.0 a read-only variable is persisted with `SET PERSIST_ONLY` and reported as waiting. MySQL 5.7 and MariaDB cannot say, and a read-only variable there cannot be fixed from a deploy: set it in the server's option file. On MariaDB `--WhatIf` reports it so too; MySQL 5.7 has no catalog of its read-only variables, so there `--WhatIf` reports that the value would change. Some settings never run as they are configured: SQL Server runs `min server memory (MB)` = `0` as 16, and MySQL rounds a persisted `innodb_buffer_pool_chunk_size` when it starts. Those are not waiting for anything, and match.

**A value out of range.** A value the target's version does not take -- below a setting's minimum, above its maximum, or not one of its words, by the engine's own catalog -- is not sent. The setting is reported as one that cannot be fixed, giving the reason, and the server keeps its value. Sending it would gain nothing: SQL Server and PostgreSQL refuse such a value, and MySQL and MariaDB hold the nearest number in range instead, which for `max_connections` = `0` can leave the deploy unable to open its next connection. MySQL 5.7 publishes no ranges, so it is held to the range every later MySQL version agrees on, and a setting whose range they do not agree on is sent to 5.7 unchecked. A release line is held to its newest patch when SchemaSmith was built, so an older patch can have a value held back that it would take: `mhnsw_default_m` over 127 on MariaDB 11.8.9, for one. A version newer than SchemaSmith knows is sent the value and judges it itself. [`--Validate`](validate.md#server-and-database-settings) warns of such a value before any deploy (`SS-SET-005`).

**A value the server rounds or limits.** Some servers take a change and keep a different value: MySQL rounds `innodb_buffer_pool_size` up to a whole number of buffer-pool chunks (128 MB by default). The setting is reported as one that cannot be fixed, naming the value the server holds -- declare that value and the next deploy matches. A change the server finishes a moment after the statement returns (MySQL 5.7 resizes the buffer pool in the background) is read again for a few seconds before it is graded.

**One line per outcome.** For example:

```
Server setting Configuration 'max degree of parallelism': 4 -> 8
Server setting Configuration 'user connections' set to 500; takes effect after a restart (running value 0)
Server setting Configuration 'user connections' is set to 500 and still waits for a restart: the server runs 0. A restart puts it in effect
Server setting Configuration 'max server memory (MB)' fix failed: <the engine's message>
Server setting Variable 'max_connections' cannot be fixed on this server: max_connections = 0: below the minimum 1 on this server's version, so it is not sent
Server setting Variable 'innodb_buffer_pool_size' cannot be fixed on this server: the server set 268435456 instead of 200000000; declare 268435456 to match it
Database setting ScopedConfiguration 'MAXDOP' cannot be fixed on this server: database-scoped configuration needs SQL Server 2016
Database setting Option 'RECOVERY' is FULL, declared SIMPLE (not fixed)
```

### When it runs

- **Server settings** run after the product's validation and before its `Before` scripts, on the primary server and on each [secondary server](#secondary-servers): configuration belongs to each instance.
- **Database settings** run in each database right after its `Setup` scripts, so a script can prepare what a setting relies on, and before the first object.
- Neither step is checkpointed: both run again on a [resumed](schemaquench.md#checkpoint-and-resume) deploy, where a setting already fixed reads as matching and is silent.
- **Under WhatIf** both read and compare, change nothing, and say what the real run would change -- including `would stop here` where it would stop.

**Permissions.** A report-only setting needs only catalog reads. Fixing needs the engine's rights: `ALTER SETTINGS` (SQL Server server configuration), `ALTER` on the database, a superuser for PostgreSQL's `ALTER SYSTEM`, `SYSTEM_VARIABLES_ADMIN` on MySQL. A missing right is reported as a failed fix with the engine's message, so a least-privilege account still gets a useful report. Each outcome is a [deployment summary](deployment-summary-report.md) row with object type `ServerSetting` or `DatabaseSetting`.

SchemaTongs captures both files from a reference server: see [Server and Database Settings](schematongs.md#server-and-database-settings) in the SchemaTongs reference.

## Complete Folder Structure

A schema package is a predictable directory tree. Every tool in the SchemaSmith toolset discovers what it needs by convention -- `Product.json` at the root, `Templates/` one level down, platform-specific script folders inside each template -- so you never have to configure paths or point a tool at individual files. Marker files and generated artifacts sit alongside the files you author, and the whole layout maps cleanly onto source control.

```
MyProduct/
  Product.json                      Product configuration (required)
  .json-schemas/                    JSON Schema files for IDE validation (generated)
    products.<platform>.schema      <platform> = sqlserver, postgresql, mysql, or mariadb
    templates.<platform>.schema
    tables.<platform>.schema
    indexedviews.sqlserver.schema             SQL Server packages
    materializedviews.postgresql.schema       PostgreSQL packages
    sequences.postgresql.schema               PostgreSQL packages
    sequences.sqlserver.schema                SQL Server packages
    sequences.mariadb.schema                  MariaDB packages
    enumtypes.postgresql.schema               PostgreSQL packages
    domaintypes.postgresql.schema             PostgreSQL packages
    events.mysql.schema                       MySQL packages
    events.mariadb.schema                     MariaDB packages
    serversettings.<platform>.schema          Packages with a ServerSettings.json
    databasesettings.<platform>.schema        Packages with a DatabaseSettings.json
  Before Product/                   SQL scripts run before all templates (when Product.json ScriptFolders declares it)
  After Product/                    SQL scripts run after all templates (when Product.json ScriptFolders declares it)
  Templates/
    TemplateName/
      Template.json                 Template configuration (required)
      Tables/                       Table definition JSON files (all platforms)
        public.customer.json
        sales.order.json
      Indexed Views/                Indexed view definitions (SQL Server only)
        dbo.vw_OrderSummary.json
      Materialized Views/           Materialized view definitions (PostgreSQL only)
        public.mv_active_orders.json
      <platform default folders>    See Default Folders above
      <custom folders>              Anything you declared in ScriptFolders
```

Table JSON files are named `schema.tablename.json` (e.g., `dbo.Customer.json`, `public.order_lines.json`). The `schema` segment mirrors the table's own `Schema` property, so it is omitted whenever the table carries no schema -- on MySQL and MariaDB (no per-table schema), and in schema templates, where the schema is the iteration variable. See [File naming](#file-naming) below. If a table or schema name contains filesystem-illegal characters, the encoded form is used in the filename (see [Filesystem-Illegal Character Encoding](#filesystem-illegal-character-encoding)).

### File naming

**Case.** A folder or file is found whatever its case, so a package means the same on Windows, Linux and macOS and in a `.zip`: `tables/` is read as `Tables/`. Two folders that differ only in case, which Linux allows, are both read. The deploy logs each one it finds under another spelling, and [`--Validate`](validate.md#file-naming) warns about it (`SS-FILE-NAME-004`). The folders above the package keep the operating system's own rule.

#### Folders nothing reads

A folder in a template that holds `.sql` or `.json` files and is neither one of the folders above nor declared in `ScriptFolders` is read by nothing. The deploy logs a WARNING that names it, and [`--Validate`](validate.md#file-naming) reports it as `SS-FILE-NAME-005`, with the name it probably meant where one is close (`Event/`: did you mean `Events`?). Under `--ExitNonZeroOnWarning` that changes an exit code of `0` to `1`. Left alone:

- anything below a folder that is read,
- a folder with a file the package names: a data delivery's `ContentFile`, or a file token,
- a folder that holds no `.sql` or `.json` file,
- the engine's own default folders, also where the template's `ScriptFolders` leaves them out,
- `Logs/`, which SchemaTongs writes, and `Docs/`, `Doc/` and `Documentation/`,
- a folder whose name starts with `.` or `_`. Rename a folder that way to keep it in the template without a warning.

#### Table files

How you name table JSON files depends on whether the template is a regular template or a schema template.

**Regular templates** use schema-prefixed filenames: `dbo.Customers.json`, `Sales.Orders.json`, `public.order_lines.json`. The prefix *mirrors* the table's `Schema` property -- it is a convention, not an input. A table's schema is read from its file content, never from its filename, so a file you renamed by hand still deploys to the same place; [`--Validate`](validate.md#file-naming) flags the drift as an `SS-FILE-NAME-003` warning rather than an error.

Omitting `Schema` is not an error either -- it falls back to the platform default (`dbo` on SQL Server, `public` on PostgreSQL, none on MySQL and MariaDB). Because the filename mirrors content, a table that omits `Schema` has no prefix to mirror, and its canonical name is the bare `order_lines.json`. Both forms are correct so long as the filename and the content agree: declare `Schema: "public"` and name the file `public.order_lines.json` (what the shipped PostgreSQL demos do), or omit both. On extraction SchemaTongs writes the omitted form for a PostgreSQL table in `public`, and keeps the prefix for a named schema; a SQL Server table keeps its schema, `dbo` included.

**Schema templates** use unqualified filenames. The schema is the iteration variable -- SchemaQuench resolves `{{SchemaName}}` at runtime for every iteration, so `Customers.json` deploys into `acme.Customers` for the `acme` tenant, `globex.Customers` for the `globex` tenant, and so on. Filenames with a schema prefix (e.g., `dbo.Customers.json`) inside a schema template's `Tables/` folder are rejected by the engine at load time; a dot in the table's own name, as in `Order.Lines.json` for a table `Order.Lines`, is no prefix. A [conditional variant](#conditional-application) names its variant after a `~`: `Customers~eu.json` and `Customers~us.json`.

**Cross-schema tables.** Every object a schema template declares lives in `{{SchemaName}}`, so a schema template cannot own an object in a specific named schema. That covers tables, indexed views and sequences on SQL Server, and tables, materialized views, enum types, domain types and sequences on PostgreSQL. Both routes to a named schema are rejected at load time: a schema-prefixed filename in its `Tables/` folder (above), and a literal `Schema` value on the object itself -- a schema template requires `Schema` to be omitted, empty, or the literal `{{SchemaName}}` token. Shared tables belong in a regular (non-schema) template that runs first in `TemplateOrder`, such as one holding `dbo.SharedConfig`; the tenants' foreign keys reach them through `RelatedTableSchema`.

The accompanying **Shared** regular template (if present) follows the regular-template convention above: `dbo.Tenants.json` on SQL Server, `countries.json` for a PostgreSQL `public` table, `reference.countries.json` for one in a named schema. Its filenames are unchanged by the presence of a schema template in the same product.

For a worked layout showing these conventions side by side, see [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md).

SQL script files can be organized into subdirectories within any script folder. All `.sql` files are discovered recursively and sorted alphabetically by full path. Two files that define one object both run, and which definition is left depends on the scripts; `--Validate` warns about such a pair ([`SS-DUP-005`](validate.md#duplication)).

---

## Conditional Application

Dev uses synthetic data and a lean index set. Staging mirrors production's footprint. Production carries the full reporting stack and the regulated columns. Without a declarative answer, those differences turn into per-environment file copies, branching pipelines, or hand-maintained deploy scripts -- the kind of drift that's fine until a column gets forgotten. `ShouldApplyExpression` is that declarative answer: a SQL fragment attached to a component that decides, at deployment time, whether the component should apply to the current target.

`ShouldApplyExpression` is the universal opt-in/opt-out switch on every component that supports it. How the result is read depends on where the gate sits:

- **On a table or one of its components** it is a SQL predicate, evaluated on the server: true declares the component, false leaves it out of this deploy -- and a component left out that already exists is dropped (see [A gate that turns off an existing object](schemaquench.md#a-gate-that-turns-off-an-existing-object)). A predicate that evaluates to NULL counts as true, so the component deploys. A leading `SELECT` is stripped, so write the predicate itself, not `SELECT CASE … THEN 1 ELSE 0 END`.
- **On a script folder or a data delivery** it runs as a query. A bare predicate is wrapped for you; a `SELECT` must return a number or boolean: `0`, NULL or no row is false, any other number is true, and a string such as `'false'` fails the deploy.

On a table, a component or a script folder, vary by environment by comparing against a script token each environment overrides -- here `DeployEnvironment`, declared in `Product.json` `ScriptTokens` and set per environment with `SmithySettings_ScriptTokens__DeployEnvironment`. A [custom property](custom-properties.md) is part of the package, so it reads the same everywhere and cannot tell environments apart. A data-delivery gate is the exception: it resolves only `{{SchemaName}}`, `{{ServerMajorVersion}}` and `{{CompatibilityLevel}}`, and a script token there stops the deploy -- gate a delivery by environment with a server-side check such as `DB_NAME() LIKE '%_dev'`.

```json
{
  "Name": "[Orders]",
  "Indexes": [
    {
      "Name": "[IX_Orders_Reporting]",
      "IndexColumns": "[ReportingDate]",
      "ShouldApplyExpression": "'{{DeployEnvironment}}' = 'Production'"
    }
  ]
}
```

The same property is available on tables, columns, indexes, foreign keys, check constraints, indexed views, materialized views, statistics, exclude constraints, full-text indexes, XML indexes, and data deliveries. Combined with [Custom Properties](custom-properties.md) and the rest of the [Script Tokens](script-tokens.md) feature surface, you can express deployment-time decisions declaratively without ever writing a separate per-environment script file.

A table declared in more than one file of a template is a variant set only when every declaration carries a `ShouldApplyExpression`. Otherwise the deploy refuses the template before touching any database (exit code `2`), naming the table and each file -- typically a leftover `public.customer.json` beside a newer `customer.json` -- and `--Validate` reports the pair as `SS-DUP-001`. Names compare exactly, so `Customer` and `customer` are two tables wherever the engine keeps them apart.

Every object declared in JSON follows the same rule: on one target, one declaration of it applies. SchemaQuench checks this per database, before it changes anything there and with the gates evaluated on that server. When two declarations of one object both apply, it exits `2` and names the object, each file and each expression that was true. It asks the server whether two spellings are one name, so `Orders` and `orders` are refused only where they would be one table. `--WhatIf` and `--Drift` refuse the package the same way.

Data deliveries are the one exception to "one match wins": when a table declares an array of deliveries, every one whose gate passes applies, in declared order -- see [Multiple Deliveries](table-json.md#multiple-deliveries) for the pattern and the delete-overlap warning that comes with it.

---

## .json-schemas Folder

Your IDE helps you write correct JSON without being configured to. The `.json-schemas/` directory at the package root contains JSON Schema definition files generated automatically by SchemaTongs **on the fly** from the live C# domain types -- no embedded files, no shipped artifacts, just a snapshot of the engine's exact current shape.

Every package JSON opens with a `$schema` key naming its schema by relative path, which is what makes an editor pick it up with no `json.schemas` entry or equivalent:

```jsonc
{
  "$schema": "../../../.json-schemas/tables.sqlserver.schema",
  "Name": "[dbo].[Orders]"
  // ... the rest of the table
}
```

SchemaTongs writes it on extraction, and `--WriteSchemasOnly` adds it to a package extracted before v2.7.0. It is ignored at deploy time, and deleting it costs you nothing but editor validation — **but it comes back**: the next extraction or `--WriteSchemasOnly` against that package adds it again, because SchemaSmith cannot tell a key you removed on purpose from one that was never written. If you would rather map the schemas yourself, expect to remove it each time rather than once. A file whose schema is missing from `.json-schemas/` is never stamped at all, so a package that keeps only some of its schemas gets references only for those.

**A package carrying the key will not load on SchemaSmith v2.6.0 or earlier**, which is worth knowing if the same package is deployed by more than one version during an upgrade.

Each file carries a platform infix matching the package's platform -- `<platform>` is `sqlserver`, `postgresql`, `mysql`, or `mariadb`:

| File | Validates |
|---|---|
| `products.<platform>.schema` | `Product.json` |
| `templates.<platform>.schema` | `Template.json` |
| `tables.<platform>.schema` | Table JSON files (`Tables/*.json`) |
| `indexedviews.sqlserver.schema` | Indexed view JSON files (SQL Server packages) |
| `materializedviews.postgresql.schema` | Materialized view JSON files (PostgreSQL packages) |
| `sequences.postgresql.schema` | Sequence JSON files (PostgreSQL packages) |
| `sequences.sqlserver.schema` | Sequence JSON files (SQL Server packages) |

| `sequences.mariadb.schema` | Sequence JSON files (MariaDB packages) |
| `enumtypes.postgresql.schema` | Enum type JSON files (PostgreSQL packages) |
| `domaintypes.postgresql.schema` | Domain type JSON files (PostgreSQL packages) |
| `events.mysql.schema` | Scheduled event JSON files (MySQL packages) |
| `events.mariadb.schema` | Scheduled event JSON files (MariaDB packages) |

| `serversettings.<platform>.schema` | `ServerSettings.json`, beside `Product.json`. Written only for a package that has the file. |
| `databasesettings.<platform>.schema` | `DatabaseSettings.json`, in a template folder. Written only for a package that has one. |

Beside them, `schemasmith-release.json` names the release and the tool that last wrote the folder -- `{ "release": "2026.12.0", "tool": "SchemaTongs" }` -- rewritten each time the schemas are. It is a record for tools that read packages; no deploy reads it, and `--Validate` ignores it.

### Settings are scoped to the engines they apply to

Not every setting means something on every engine, and a generated schema reflects that in one of two ways.

**Most inapplicable settings are simply absent.** `MemoryOptimized` is a SQL Server table property, so it appears in `tables.sqlserver.schema` and in no other engine's table schema; `RowLevelSecurity` and `ExcludeConstraints` appear only in the PostgreSQL one, `Partitioning` in the PostgreSQL, MySQL and MariaDB ones but not the SQL Server one, where a table is placed with `PartitionScheme` and `PartitionColumn` instead. Of the ~70 table properties, more than 50 differ by engine. The shared `Product.json` and `Template.json` shapes are filtered the same way:

| Setting | Offered in `products.*` / `templates.*` |
|---|---|
| `DropSchemaBoundDependents` | SQL Server |
| `CdcFilegroup` (template level) | SQL Server |
| `CdcSupportsNetChanges` (template level) | SQL Server |
| `DropExcludeConstraintsRemovedFromProduct` | PostgreSQL |
| `DropStatisticsRemovedFromProduct` | SQL Server and PostgreSQL |
| `DropViewsRemovedFromProduct` | SQL Server and PostgreSQL |
| `UpdateFillFactor` (template level) | SQL Server and PostgreSQL |

**In `products.*` and `templates.*`, a setting kept for more than one engine names them.** `DropStatisticsRemovedFromProduct`, `DropViewsRemovedFromProduct` and template-level `UpdateFillFactor` all carry `"SQL Server and PostgreSQL only."`, in both files they appear in. Within these two shapes a note is reliable in one direction: no setting offered on every engine carries one, so a note does mean the setting is restricted. The reverse does not follow -- a restricted setting may simply have no description at all, as `ServerToQuench` does.

**The table-level drop-control overrides are scoped the same way.** Each `Drop<Thing>RemovedFromProduct` property on a table overrides a value inherited from the template or product, and a table schema offers only the overrides that apply to its engine. `DropExcludeConstraintsRemovedFromProduct` appears only in `tables.postgresql.schema` and says `PostgreSQL only.`; `DropStatisticsRemovedFromProduct` appears only in `tables.sqlserver.schema` and `tables.postgresql.schema` and says `SQL Server and PostgreSQL only.` -- the same engines and the same note it carries in `products.*` and `templates.*`. MySQL and MariaDB have no separate statistics objects for it to act on.

Setting one where it does not belong is no longer silently accepted. `--Validate` reports it as `SS-JSON-001` (`unexpected property`) -- an **Error**-severity finding, so the run exits `2` and fails a CI gate. The package still loads and every other check still runs: it is a lint, not a load failure.

Because the schemas are regenerated every time SchemaTongs writes a package, they always match the current engine. If you've hand-edited any of them to add a custom validation fragment under `Extensions`, that fragment is preserved through regeneration -- see [Custom Properties: JSON Schema Validation](custom-properties.md#json-schema-validation).

---

## ZIP Package Support

SchemaQuench can consume schema packages as ZIP archives. When the `SchemaPackagePath` configuration value points to a `.zip` file, SchemaQuench reads the package directly from the archive without extracting it to disk first.

Requirements:

- The ZIP must contain the standard schema package folder structure.
- The `Product.json` file must be at the root of the archive (not nested inside an extra directory).
- All relative paths within the package must match the standard layout described in [Complete Folder Structure](#complete-folder-structure).

This is useful for deployment pipelines where the schema package is built as a single artifact.

---

## Filesystem-Illegal Character Encoding

Object names can contain characters that are illegal in file paths on Windows, macOS, or Linux. SchemaTongs uses a percent-encoding scheme to safely map these names to filenames.

| Character | Encoded As |
|---|---|
| `\` | `%5C` |
| `/` | `%2F` |
| `:` | `%3A` |
| `*` | `%2A` |
| `?` | `%3F` |
| `"` | `%22` |
| `<` | `%3C` |
| `>` | `%3E` |
| `\|` | `%7C` |
| `%` | `%25` |

**Additional rules:**

- **Leading spaces and dots** are encoded (`%20` for space, `%2E` for dot) because many filesystems strip or reject them at the start of filenames.
- **Trailing spaces and dots** are similarly encoded.
- **Reserved Windows device names** (CON, PRN, AUX, NUL, COM1--COM9, LPT1--LPT9) have their first character percent-encoded.

- **Control characters** (anything below a space, such as a tab) are encoded as `%` and their two-digit hex code -- a tab is `%09`. Windows refuses them in a file name.

SchemaQuench decodes these filenames transparently when reading definitions. You generally don't need to worry about encoding unless you're creating JSON files by hand for tables with unusual names.

---

## Schema Templates

Schema templates fan a single declarative template out across multiple schemas inside one database. You write the template once -- tables, procedures, views, migration scripts -- and SchemaQuench runs it once per schema returned by the `SchemaIdentificationScript` query, injecting the active schema name as the `{{SchemaName}}` token at every step. The most common use is multi-tenant SaaS where each tenant owns their own schema, but any pattern that needs the same object shape replicated across schemas works the same way. For a full narrative walkthrough, see [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md).

Schema templates are supported on **SQL Server and PostgreSQL only**. MySQL and MariaDB use a database-per-tenant model instead -- there is no sub-database schema namespace to fan out across. On MySQL and MariaDB the `SchemaIdentificationScript` field is still *accepted*, but only as a **deprecated backward-compat alias** for `DatabaseIdentificationScript` (they conflate schema and database): its value migrates into `DatabaseIdentificationScript` when that field is empty, a deprecation warning advises renaming, and no schema fan-out occurs. New MySQL and MariaDB packages should use `DatabaseIdentificationScript` directly.

### Discovery query

`SchemaIdentificationScript` is the mode switch. When this field is present and non-empty on a `Template.json`, the template becomes a schema template. The value is a SQL query that returns one column and any number of rows; each row is a schema name, and SchemaQuench runs the full template once per returned row.

| Property | Type | Default | Description |
|---|---|---|---|
| `SchemaIdentificationScript` | string | not present | Query returning one column, N rows. Each row is a schema name for one iteration. |

The query runs against each target database identified by `DatabaseIdentificationScript`. If both are present, the engine computes the full cross-product: every `(database, schema)` pair runs as an independent iteration. Token replacement applies to the query body before execution, so you can reference `{{ScriptTokens}}` or `<*Query*>` tokens in the discovery query itself.

The active schema name is available to every part of the iteration as `{{SchemaName}}` -- in table `Name` and `Schema` fields, in procedure and view SQL bodies, in migration script filenames, in `VersionStampScript`, and in user-defined script tokens. See [{{SchemaName}}](script-tokens.md#schemaname) in the Script Tokens reference for availability rules and resolution timing.

#### Reserved schema names

A small set of platform-built-in schemas can't be used as iteration targets. If your discovery query returns one of these names, the engine fails the iteration with an error naming the offending schema and pointing you at the "shared content lives in a regular template" remediation. The reserved sets are:

- **SQL Server:** `dbo`, `sys`, `INFORMATION_SCHEMA`, `guest`, plus the fixed database roles that double as schemas (`db_owner`, `db_accessadmin`, `db_securityadmin`, `db_ddladmin`, `db_backupoperator`, `db_datareader`, `db_datawriter`, `db_denydatareader`, `db_denydatawriter`).
- **PostgreSQL:** `public`, `pg_catalog`, `pg_toast`, `information_schema`, plus any schema matching the `pg_temp_*` or `pg_toast_temp_*` wildcards (Postgres uses these for session-scoped temp objects). The names are matched as written, so a schema `"Public"` is an ordinary one.

Shared content (lookup tables, audit logs, dimension data) belongs in a regular template that runs once per database, not in a schema-template iteration. The reserved-name guard is the engine's way of catching a discovery query that accidentally returns `public` or `dbo` instead of a real tenant schema.

### Cross-tenant references

A schema template deploys every declaration once per tenant, so a schema it names outright is the same schema for every tenant. That is what a reference into shared content needs, and the wrong thing for a reference that should stay inside the tenant.

The objects a schema template declares -- tables, indexed views, materialized views, enum types, domain types, sequences -- always live in `{{SchemaName}}`. A `Schema` set to anything else is refused when the template loads, before the product's scripts run, so no object can be pinned to one schema. Two declarations can still name a schema outright:

| Declaration | Names a schema outright when |
|---|---|
| A foreign key's `RelatedTableSchema` | It is set to a schema rather than left out (left out, it is `{{SchemaName}}`). |
| A `DataType` on a column, domain type or sequence | The type is schema-qualified: `acme.customer_tier`, `[acme].[Phone]`. Only the qualifier is read. |

When SchemaQuench discovers a schema template's tenants in a database, before it deploys to them, it compares each schema named outright with that template's tenants in that database and writes a warning to the deploy log for each match. The check reads only the tenant list discovery already returned, so it runs no query of its own, and it runs the same way on a real deployment, under `--WhatIf` and under `--Drift`:

- **Another tenant.** A foreign key or type that names another tenant of the same template makes every other tenant's copy reach into that tenant. The deployment goes ahead; the warning names the template, the table's file, the declaration and the tenant, and gives both fixes: leave `RelatedTableSchema` out (or qualify the type with `{{SchemaName}}`) so each tenant uses its own, or exclude that schema from the `SchemaIdentificationScript`.
- **The only tenant.** A reference to the template's only tenant in that database deploys as intended today and reaches across tenants once a second one is added, so it is warned too. A run whose `TemplateTargets` narrows the schemas to the one that is named is this case.
- **Not a tenant.** A reference to a schema the template does not deploy to in that database -- `dbo`, `public`, a `common` schema -- is the shared-content pattern and is not reported. Neither is another template's tenant, a template that discovered no tenants, or anything inside a script body.

Names compare as the engine stores them: ignoring case on SQL Server, exactly on PostgreSQL. An unquoted qualifier in a PostgreSQL `DataType` is folded to lowercase first, as PostgreSQL folds it. The warnings are ordinary warnings, so `--ExitNonZeroOnWarning` turns them into exit code `1`. `--Validate` reports the same references as `SS-TEN-001` when the `SchemaIdentificationScript` selects the tenant they name as a string literal (see [--Validate](validate.md#schema-templates)); a tenant read from a table is known only at deploy time.

> **Note:** The hub layout -- a discovery query that returns a `main` schema along with the tenants, with shared tables pinned to `main` -- does not deploy: the pinned table is refused at load. Keep `main` out of the discovery query, deploy its tables from a regular template that runs earlier in `TemplateOrder`, and point the tenants' foreign keys at them with `RelatedTableSchema`. Those keys then name a schema that is not a tenant, and are quiet.

### Auto-create schemas

| Property | Type | Default | Description |
|---|---|---|---|
| `CreateSchemaIfMissing` | bool | `false` | When `true`, the engine emits `CREATE SCHEMA` for any schema returned by `SchemaIdentificationScript` that does not yet exist on the target database. |

When `false` (the default), an iteration whose schema doesn't exist fails immediately with a clear error. This is the safer behavior: a typo in your discovery query should not silently create schemas in production.

> **Warning:** `CreateSchemaIfMissing: true` requires the deployment user to have `CREATE SCHEMA` permission on SQL Server or `CREATE` on the database on PostgreSQL. The default `false` is intentional fail-fast: if the discovery query returns an unexpected schema name, you want an error, not a new schema.

Set `CreateSchemaIfMissing: true` when you're running a fully automated onboarding pipeline and the deployment user is trusted to create schemas. Many teams prefer to create schemas via an explicit stored procedure (`OnboardTenant`) in the Shared template and leave this `false`.

### AllowParallel

| Property | Type | Default | Description |
|---|---|---|---|
| `AllowParallel` | bool | `true` | When `false`, iterations of this schema template run serially regardless of the global `MaxThreads` setting. |

When `true` (the default), schema iterations can run in parallel up to the `MaxThreads` limit, across schemas and databases. Templates run one at a time, so they never share the pool with another template. Parallel execution is safe: each iteration touches its own schema namespace and converges independently.

> **Tip:** Set `AllowParallel: false` to force this template's iterations to run one at a time -- useful to cap concurrent load on a resource-constrained target, or when the template's own migration scripts perform DDL that can't run concurrently. Parallel iteration is otherwise the production-realistic default; both TenantCRM demos ship `AllowParallel: true`.

### Failure isolation

| Property | Type | Default | Description |
|---|---|---|---|
| `ContinueOnSchemaFailure` | bool | `true` | When `false`, the first failing schema iteration stops the dispatcher: no new iterations start, in-flight iterations drain, and subsequent templates in `TemplateOrder` do not run. |

When `true` (the default), a single schema iteration's failure does not abort the others -- remaining iterations continue and the product run exits non-zero after all iterations have completed or failed. This matches the database-level isolation behavior that most teams already rely on.

Set `ContinueOnSchemaFailure: false` for deployments where any single-tenant failure is a hard stop -- for example, a CI environment where partial deployment is worse than no deployment.

For the execution-flow detail and interaction with `MaxThreads`, see [ContinueOnSchemaFailure](schemaquench.md#continueonschemafailure) in the SchemaQuench reference.

### Complete example

This is the `TenantWorkspace/Template.json` from the SQL Server TenantCRM demo -- a real schema template with all four fields declared:

```json
{
  "Name": "TenantWorkspace",
  "DatabaseIdentificationScript": "SELECT [name] FROM master.sys.databases WHERE [name] = '{{TenantCRMDb}}'",
  "SchemaIdentificationScript": "SELECT [Name] FROM dbo.Tenants WHERE [Status] = N'Active' ORDER BY [Name]",
  "RequireAtLeastOneTarget": false,
  "CreateSchemaIfMissing": false,
  "AllowParallel": true,
  "ContinueOnSchemaFailure": true,
  "VersionStampScript": "PRINT 'TenantCRM TenantWorkspace [{{SchemaName}}] {{ReleaseVersion}}'",
  "ScriptFolders": [
    { "FolderPath": "Before Scripts", "QuenchSlot": "Before" },
    { "FolderPath": "Functions",      "QuenchSlot": "Objects", "ObjectType": "Functions" },
    { "FolderPath": "Views",          "QuenchSlot": "Objects", "ObjectType": "Views" },
    { "FolderPath": "Procedures",     "QuenchSlot": "Objects", "ObjectType": "Procedures" },
    { "FolderPath": "Triggers",       "QuenchSlot": "Objects", "ObjectType": "Triggers" }
  ]
}
```

`RequireAtLeastOneTarget: false` here handles a fresh installation where no tenants have been onboarded yet -- the schema template finds zero rows, treats it as a no-op, and the product run succeeds so the `Initialize` and `Shared` templates still complete. The PostgreSQL TenantCRM demo is identical in structure and ships `AllowParallel: true`, so tenants deploy concurrently.

---

## Related Documentation

- [Table JSON Reference](table-json.md) -- Columns, keys, indexes, constraints, data delivery and every table-level feature
- [Declared Objects Reference](declared-objects.md) -- Sequences, domain and enum types, scheduled events, indexed and materialized views
- [Custom Properties](custom-properties.md) -- The `Extensions` carrier and how to attach metadata to any component
- [Script Tokens Reference](script-tokens.md) -- Token replacement, advanced tags, automatic tokens
- [Configuration Reference](configuration.md) -- Settings files for SchemaQuench, SchemaTongs, and DataTongs
- [SchemaTongs Reference](schematongs.md) -- Extraction tool that creates schema packages
- [SchemaQuench Reference](schemaquench.md) -- Deployment tool that applies schema packages
- [Core Concepts](../guide/03-core-concepts.md) -- Conceptual overview of products, templates, and the deployment model
