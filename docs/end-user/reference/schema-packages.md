# Schema Packages Reference

A schema package is your database's source of truth -- the complete, version-controlled definition of what your databases should look like. Every tool in the SchemaSmith toolset revolves around this one structure: SchemaTongs casts packages from live databases, SchemaQuench quenches them onto target servers, and DataTongs adds reference data alongside your schema. The same package format works for **SQL Server**, **PostgreSQL**, **MySQL**, and **MariaDB** -- one shape, one workflow, four engines. Each package is bound to its declared platform, so the four package types stay distinct even where MySQL and MariaDB share an engine family.

This document is the authoritative reference for every file, folder, property, and format in a schema package.

---

## Product.json

The `Product.json` file sits at the root of the schema package and is the top-level configuration -- the starting point for every deployment. Every package must have exactly one.

### Properties

| Property | Type | Default | Required | Description |
|---|---|---|---|---|
| `Name` | string | | Yes | Product name. Automatically added as a `{{ProductName}}` script token. Used for migration script tracking and version stamping. |
| `Platform` | string | | Yes | Target platform. Valid values: `"SqlServer"`, `"PostgreSQL"`, `"MySQL"`, `"MariaDb"`. Determines which platform adapter handles deployment, extraction, and the default folder set. |
| `ValidationScript` | string | | No | Recommended. SQL expression run on the server connection before any deployment work. Must return a truthy value or the quench aborts with `Invalid server for this product`. Omitted or blank, the check is skipped and the run proceeds; `--Validate` does not require it either. Supports token replacement. |
| `TemplateOrder` | string[] | `[]` | No | Ordered list of template directory names. Templates are quenched in this order. Each entry is the name of a folder directly under `Templates/`, matched without regard to case on every OS -- not a path: an entry with a path separator, `.` or `..`, a leading or trailing space, a trailing dot, or any of `< > : " \| ? *` is refused, as is one that matches no folder, by the deploy and by `--Validate`. |
| `ScriptTokens` | object | `{}` | No | Key-value pairs for `{{TokenName}}` replacement in scripts and SQL properties. See the [Script Tokens Reference](script-tokens.md). |
| `BaselineValidationScript` | string | | No | SQL expression evaluated after server validation but before template processing. |
| `VersionStampScript` | string | | No | SQL executed once after all templates complete successfully. Typically records the release version on the server. It runs on the server's admin connection (`master` / `postgres` / `information_schema`), so name each table with its database. PostgreSQL has no cross-database statements: stamp from a template-level `VersionStampScript` there, or with a server-scoped statement such as `COMMENT ON DATABASE`, which needs the database's owner or a superuser. |
| `DropUnknownIndexes` | bool | `false` | No | When `true`, the table quench drops indexes on managed tables that aren't defined in the table JSON. |
| `MinimumVersion` | string | | No | Minimum target server version floor. Optional; omit to deploy against any version. If any resolved target is below the floor, SchemaQuench aborts before touching anything. See [Settings intent](#settings-intent) below. |
| `CheckConstraintStyle` | string | `"ColumnLevel"` | No | Controls how SchemaTongs writes check constraints during extraction: `"ColumnLevel"` (inline `CheckExpression` on the column) or `"TableLevel"` (named constraints in the `CheckConstraints` array). SQL Server and PostgreSQL only -- MySQL always extracts table-level, and on MariaDB a check named after its column is extracted as that column's `CheckExpression` whatever this says (see [Check Constraints](#check-constraints)). |
| `ScriptFolders` | array | `[]` | No | Optional product-level folder definitions. Used to add custom folder paths or assign secondary-server filtering. See [Custom Script Folders](#custom-script-folders). |
| `BranchNameFile` | string | `"{{repo_path}}/.git/HEAD"` | No | Path to the file SchemaSmith reads to derive the `{{BranchName}}` automatic token. Default points at Git's `HEAD`. Use any VCS that exposes the current branch as a single-line file (Mercurial's `.hg/branch`, Subversion working-copy markers, etc.); the only requirement is that the file exists and contains the branch identifier somewhere on its first line. |
| `BeforeBranchNameMask` | string | `"ref: refs/heads/"` | No | Prefix to strip from the line read out of `BranchNameFile`. Default matches Git's `ref: refs/heads/<branch>` format. Set to `""` for VCSs whose branch file already contains the bare branch name. |
| `AfterBranchNameMask` | string | `""` | No | Suffix to strip after the prefix is removed. Default empty. Set when your VCS appends extra text after the branch name. |
| `DropTablesRemovedFromProduct` | bool | `true` | No | Product tier of the [drop cascade](#drop-cascade) for tables SchemaSmith owns that the package no longer declares. See [DropTablesRemovedFromProduct](configuration.md#droptablesremovedfromproduct). |
| `DropColumnsRemovedFromProduct` | bool | omitted = inherit | No | Product tier of the [drop cascade](#drop-cascade) for columns of declared tables. See [DropColumnsRemovedFromProduct](configuration.md#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | omitted = inherit | No | Product tier for foreign keys. See [DropForeignKeysRemovedFromProduct](configuration.md#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | omitted = inherit | No | Product tier for check constraints. See [DropCheckConstraintsRemovedFromProduct](configuration.md#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | omitted = inherit | No | **PostgreSQL only.** Product tier for exclusion constraints. See [DropExcludeConstraintsRemovedFromProduct](configuration.md#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Product tier for statistics. See [DropStatisticsRemovedFromProduct](configuration.md#dropstatisticsremovedfromproduct). |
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

**MinimumVersion** -- Declares the engine-version floor the product requires. Declare it when the product depends on DDL or behavior that a known-old engine version lacks, or when you want a clean abort rather than a partial deployment against an unsupported server. SchemaQuench detects the version of every resolved target before any deployment work begins. If any target is below the declared floor, the entire run aborts -- no partial deploy, no side effects -- and the diagnostic names each below-floor target with its detected version. SQL Server accepts a major version number (`16`) or a release year (`2022`, `2019`, `2017`, `2016`); PostgreSQL accepts a major number (`15`, `16`, `17`); MySQL accepts `major.minor` (`8.0`, `8.4`) or `major.minor.patch` (`8.0.30`); MariaDB accepts `major.minor` (`10.6`, `11.4`) or `major.minor.patch` (`10.6.4`). A patch is compared patch for patch. A pre-release suffix, such as PostgreSQL `18beta1`, reads as its leading number. An unparseable value is a configuration error that aborts at startup. If the target version cannot be determined, that is also a hard error -- SchemaSmith never deploys blind. See [SchemaQuench -- Engine Version Compatibility](schemaquench.md#engine-version-compatibility) for the full pre-flight behavior and supported engine floors.

### Drop cascade

A drop-by-absence flag is a decision about data loss, so SchemaSmith lets the people closest to each object make it: the seven `Drop…RemovedFromProduct` flags for tables, columns, foreign keys, check constraints, exclude constraints, statistics and indexes, `DropUnknownIndexes` and `DropSchemaBoundDependents` can be declared at up to four levels -- the environment's [settings](configuration.md#droptablesremovedfromproduct), `Product.json`, `Template.json` and, for the table-scoped flags, the table file itself. The levels combine the same way for each of them:

- A level that **omits** the flag changes nothing.
- A level that declares **`false`** turns the drop off for everything beneath it, and no lower level can turn it back on.
- A level that declares **`true`** turns it on, but only while no level above it has said `false`.
- The **table-level** override can only turn a drop off for that table; it never re-enables one a higher level disabled.

When no level declares one, the seven `Drop…RemovedFromProduct` flags are on and `DropUnknownIndexes` and `DropSchemaBoundDependents` are off. Two drop flags sit outside this cascade and are off unless set: `DropEventsRemovedFromProduct`, read only from the environment's settings, and MariaDB's `DropPeriodsRemovedFromProduct`, read from the environment's settings and the table file, where a table's own `true` or `false` replaces the environment's value for that table. With [`PreventDrop`](configuration.md#preventdrop) set in the environment, the seven flags, `DropUnknownIndexes`, `DropEventsRemovedFromProduct` and the environment's `DropPeriodsRemovedFromProduct` are forced off whatever the package says. `RebuildPolicy` does not cascade this way either: the nearest level that declares a policy wins whole, and a policy declared on a table does not pick up fields it omits from a higher level.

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
| `Name` | string | | Yes | Template name. Must match the containing directory name. Automatically added as a `{{TemplateName}}` script token. |
| `DatabaseIdentificationScript` | string | | No | SQL query that returns one or more database names. SchemaQuench reads the first column of each row. Supports token replacement. Omitted or blank, the template names no database: SchemaQuench logs `Template <name> has no DatabaseIdentificationScript, so it names no database to deploy to -- skipped.` and moves on to the next template. (On MySQL and MariaDB a legacy `SchemaIdentificationScript` is migrated into this field first.) |
| `IdentificationDatabase` | string | | No | Re-targets which database the `DatabaseIdentificationScript` runs against. Empty (the default) uses the platform init database. Point it at a control-plane registry database to enumerate a roster from a registry table. Token-resolvable. See [Template settings intent](#template-settings-intent). |
| `VersionStampScript` | string | | No | SQL executed per database after that database's quench completes successfully. |
| `UpdateFillFactor` | bool | `true` | No | When `true`, the table quench updates index fill factors to match the JSON definitions. OR'd with table-level and index-level `UpdateFillFactor` settings. |
| `CdcFilegroup` | string | | No | **SQL Server only.** The filegroup CDC change tables go on, for every `EnableCDC` table in this template that does not set its own `CdcFilegroup`. Unset leaves placement alone. See [Where change tables go](#where-change-tables-go). |
| `CdcSupportsNetChanges` | bool | | No | **SQL Server only.** Whether capture instances support net changes, for every `EnableCDC` table in this template that does not set its own. Unset: off for a new table, SQL Server's default when CDC is turned on for an existing table, unchanged on rotation. See [Net changes](#net-changes). |
| `IndexOnlyTableQuenches` | bool | `false` | No | When `true`, the table quench only manages indexes, statistics, XML/full-text indexes. Skips table creation, column changes, and foreign key management. A declared table that is not present on the target **fails the deploy** -- see [Template settings intent](#template-settings-intent) below. |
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
| `DropIndexesRemovedFromProduct` | bool | omitted = inherit | No | Template tier. See [DropIndexesRemovedFromProduct](configuration.md#dropindexesremovedfromproduct). |
| `DropUnknownIndexes` | bool | omitted = inherit | No | Template tier of the [drop cascade](#drop-cascade) for indexes the package never declared. See [DropUnknownIndexes](configuration.md#dropunknownindexes). |
| `DropSchemaBoundDependents` | bool | omitted = inherit | No | **SQL Server only.** Template tier. See [DropSchemaBoundDependents](configuration.md#dropschemabounddependents). |
| `RebuildPolicy` | object | omitted = inherit | No | Template tier of the rebuild policy; the nearest declared policy wins whole. See [RebuildPolicy](configuration.md#rebuildpolicy). |

### Template settings intent

**UpdateFillFactor** -- Three levels (template, table, index) are OR'd together: if any level is true for a given index, its fill factor gets updated. Template defaults to `true` (enforce from the start for new products). For teams managing existing drift, set template-level to `false` and enable per-index or per-table as you verify alignment.

**RequireAtLeastOneTarget** -- A safety net for misconfigured `DatabaseIdentificationScript` (and `SchemaIdentificationScript`) queries. When discovery returns zero targets and `RequireAtLeastOneTarget` is `true` (the default), SchemaQuench aborts immediately rather than silently deploying nothing. Set to `false` only for templates that legitimately target zero databases (or zero `(database, schema)` pairs) in some environments.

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
- **Never remove it.** Scripted objects are not dropped by absence — that applies only to tables, their components, and materialized views. Deleting the file stops SchemaSmith creating the extension; it does not uninstall one that is already there. That is deliberate: `DROP EXTENSION` cascades into every column, index, and constraint that depends on its types, which is not something a package edit should be able to do.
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

**Prerequisites folder.** SchemaTongs writes what a package needs but does not model to `Prerequisites/`, such as the [Always Encrypted keys](#always-encrypted-sql-server) its columns use and the partition functions and schemes its tables are stored on. Each script creates only what is missing and leaves what exists alone, so it is safe on every deploy. It runs in the Objects pass, which comes before table creation; the Before slot runs after it. SchemaTongs rewrites these scripts in full on every extraction. Their first line records a hash of the rest, and `--Validate` warns about a hand edit the next extraction would overwrite (`SS-GEN-001`). Delete that line to make a script your own. A template that lists its folders gets `Prerequisites` added, first, the first time SchemaTongs writes one. It is not part of a schema template, because what it creates belongs to the database.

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

MariaDB has a native `SEQUENCE` object and so gets a `Sequences/` folder; MySQL has no equivalent at any version, which is why its default set has none -- a `Sequences/` folder in a MySQL package is simply not read. `Packages/` is MariaDB's too (10.3+), and a template declares it only once a package has been extracted into it.

Tables are always loaded from `Tables/` regardless of platform. SQL Server adds `Indexed Views/`; PostgreSQL adds `Materialized Views/`. These are not script folders -- they hold structured JSON object definitions, not `.sql` files.

---

## Quench Slot Reference

`TemplateQuenchSlot` controls when in the deployment lifecycle a folder's scripts run.

| Slot | Behavior |
|---|---|
| `Setup` | Database settings and options the rest of the template relies on, such as turning on CDC or Change Tracking. Runs before the first object and before any table is touched. Sequential, and **runs on every deploy** -- write each script to check before it changes anything. The first error stops the deploy. No default folder uses it. See [The Setup slot](schemaquench.md#the-setup-slot). |
| `Before` | One-time migration scripts that run after initial object creation and new table creation, but before table modifications. Use for data preparation that must happen before columns are altered or dropped. Sequential, tracked. |
| `Objects` | Database objects that may have cross-dependencies (schemas, types, catalogs, functions, views, procedures). The retry loop resolves creation order automatically. |
| `BetweenTablesAndKeys` | Migration scripts that need the table structure to exist but must run before foreign key constraints are enforced. Typical use: populating a new NOT NULL column before FKs block the data load. Sequential, tracked. |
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

**Sequential, tracked** -- Template-level migration scripts run in alphabetical order. Each script's completion is recorded in the `CompletedMigrationScripts` table and won't run again on subsequent quenches. A script whose file name ends in `[ALWAYS]` (uppercase, just before `.sql`) runs every time regardless of tracking; the marker anywhere else in the name is ignored, and the script runs once (`--Validate` warns about it).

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

| `Fix`, `OnDrift` | Differs, not fixed | Fixed and in effect | Fixed, takes effect after a restart | Fix failed, or cannot be fixed here |
|---|---|---|---|---|
| `false`, `Warn` | warning | -- | -- | -- |
| `false`, `Error` | **error**, and the step stops before changing anything | -- | -- | -- |
| `false`, `Ignore` | info | -- | -- | -- |
| `true`, `Warn` | -- | info | warning | warning |
| `true`, `Error` | -- | info | **error**, and the deploy stops after the step | **error**, and the deploy stops after the step |
| `true`, `Ignore` | -- | info | info | info |

A setting that matches is silent. A fix that takes effect now but is lost at the next restart -- `SET GLOBAL` on MySQL 5.7 and MariaDB, a SQL Server trace flag -- is a fix with a warning under every policy that fixes; the next deploy after a restart finds the drift and fixes it again. A trace flag's warning says to add `-T<n>` to the server's startup parameters to keep it.

**Waiting for a restart.** SQL Server reports a change as waiting when the configured value and the value in use differ after `RECONFIGURE`; PostgreSQL reports it in `pg_settings.pending_restart`; on MySQL 8.0 a read-only variable is persisted with `SET PERSIST_ONLY` and reported as waiting. MySQL 5.7 and MariaDB cannot say, and a read-only variable there cannot be fixed from a deploy.

**A value the server rounds or limits.** Some servers take a change and keep a different value: MySQL rounds `innodb_buffer_pool_size` up to a whole number of buffer-pool chunks (128 MB by default), and cuts a value past a variable's limit to the limit. The setting is reported as one that cannot be fixed, naming the value the server holds -- declare that value and the next deploy matches. A change the server finishes a moment after the statement returns (MySQL 5.7 resizes the buffer pool in the background) is read again for a few seconds before it is graded.

**One line per outcome.** For example:

```
Server setting Configuration 'max degree of parallelism': 4 -> 8
Server setting Configuration 'user connections' set to 500; takes effect after a restart (running value 0)
Database setting Option 'COMPATIBILITY_LEVEL' fix failed: <the engine's message>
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
    enumtypes.postgresql.schema               PostgreSQL packages
    domaintypes.postgresql.schema             PostgreSQL packages
    events.mysql.schema                       MySQL packages
    events.mariadb.schema                     MariaDB packages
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

How you name table JSON files depends on whether the template is a regular template or a schema template.

**Regular templates** use schema-prefixed filenames: `dbo.Customers.json`, `Sales.Orders.json`, `public.order_lines.json`. The prefix *mirrors* the table's `Schema` property -- it is a convention, not an input. A table's schema is read from its file content, never from its filename, so a file you renamed by hand still deploys to the same place; [`--Validate`](validate.md#file-naming) flags the drift as an `SS-FILE-NAME-003` warning rather than an error.

Omitting `Schema` is not an error either -- it falls back to the platform default (`dbo` on SQL Server, `public` on PostgreSQL, none on MySQL and MariaDB). Because the filename mirrors content, a table that omits `Schema` has no prefix to mirror, and its canonical name is the bare `order_lines.json`. Both forms are correct so long as the filename and the content agree: declare `Schema: "public"` and name the file `public.order_lines.json` (what the shipped PostgreSQL demos do), or omit both. On extraction SchemaTongs writes the omitted form for a PostgreSQL table in `public`, and keeps the prefix for a named schema; a SQL Server table keeps its schema, `dbo` included.

**Schema templates** use unqualified filenames. The schema is the iteration variable -- SchemaQuench resolves `{{SchemaName}}` at runtime for every iteration, so `Customers.json` deploys into `acme.Customers` for the `acme` tenant, `globex.Customers` for the `globex` tenant, and so on. Filenames with a schema prefix (e.g., `dbo.Customers.json`) inside a schema template's `Tables/` folder are rejected by the engine at load time. A [conditional variant](#conditional-application) names its variant after a `~`: `Customers~eu.json` and `Customers~us.json`.

**Cross-schema tables.** A schema template cannot own a table in a specific named schema. Both routes to it are rejected at load time: a schema-prefixed filename in its `Tables/` folder (above), and a literal `Schema` value on the table itself -- a schema template requires `Schema` to be omitted, empty, or the literal `{{SchemaName}}` token, because the table lives in `{{SchemaName}}` by construction. Put shared, fixed-schema tables such as `dbo.SharedConfig` in the accompanying regular template that runs first in `TemplateOrder`.

The accompanying **Shared** regular template (if present) follows the regular-template convention above: `dbo.Tenants.json` on SQL Server, `countries.json` for a PostgreSQL `public` table, `reference.countries.json` for one in a named schema. Its filenames are unchanged by the presence of a schema template in the same product.

For a worked layout showing these conventions side by side, see [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md).

SQL script files can be organized into subdirectories within any script folder. All `.sql` files are discovered recursively and sorted alphabetically by full path.

---

## Table JSON Format -- Shared Properties

Every table definition file declares exactly one table. The shared properties below appear on every platform; platform-specific extensions follow in the next section.

| Property | Type | Default | Required | Description |
|---|---|---|---|---|
| `Name` | string | | Yes | Table name. SQL Server and MySQL accept the platform's quote style, `[Customer]` or `` `customer` ``, as well as a bare name. On PostgreSQL write it bare, `customer`: PostgreSQL keeps a double quote as part of a name, so a wrapped name is unwrapped with a warning (`SS-IDENT-003`). |
| `Description` | string | | No | A description stored on the table itself: the `MS_Description` extended property on SQL Server, `COMMENT ON TABLE` on PostgreSQL, the table `COMMENT` on MySQL and MariaDB. See [Descriptions](#descriptions). |
| `Columns` | array | `[]` | Yes | Column definitions. See [Columns](#columns). |
| `Indexes` | array | `[]` | No | Index and constraint definitions. See [Indexes](#indexes). |
| `ForeignKeys` | array | `[]` | No | Foreign key definitions. See [Foreign Keys](#foreign-keys). |
| `CheckConstraints` | array | `[]` | No | Table-level check constraint definitions. See [Check Constraints](#check-constraints). |
| `ShouldApplyExpression` | string | | No | SQL predicate evaluated at quench time, after its tokens are resolved. When it is false, the table is not declared on this database: it is not created, and an existing table the product owns is dropped under `DropTablesRemovedFromProduct`. See [Conditional Application](#conditional-application) and [A gate that turns off an existing object](schemaquench.md#a-gate-that-turns-off-an-existing-object). |
| `VariantName` | string | | No | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `OldName` | string | | No | Previous table name. When set and a table of that name exists where the declared one does not, it is renamed before anything else is changed. Clear after the rename has been deployed everywhere. See [Renames with OldName](#renames-with-oldname). |
| `DataDelivery` | object | `null` | No | Declarative data delivery configuration for this table. See [DataDelivery](#datadelivery). |
| `DropColumnsRemovedFromProduct` | bool | omitted = inherit | No | Table tier of the [drop cascade](#drop-cascade): `false` keeps this table's undeclared columns whatever the template, product and environment say; `true` cannot re-enable a drop a higher level turned off. An authored choice no catalog records, so SchemaTongs carries it forward from the existing file on re-extraction. See [DropColumnsRemovedFromProduct](configuration.md#dropcolumnsremovedfromproduct). |
| `DropForeignKeysRemovedFromProduct` | bool | omitted = inherit | No | Table tier, as above. See [DropForeignKeysRemovedFromProduct](configuration.md#dropforeignkeysremovedfromproduct). |
| `DropCheckConstraintsRemovedFromProduct` | bool | omitted = inherit | No | Table tier, as above. See [DropCheckConstraintsRemovedFromProduct](configuration.md#dropcheckconstraintsremovedfromproduct). |
| `DropExcludeConstraintsRemovedFromProduct` | bool | omitted = inherit | No | **PostgreSQL only.** Table tier, as above. See [DropExcludeConstraintsRemovedFromProduct](configuration.md#dropexcludeconstraintsremovedfromproduct). |
| `DropStatisticsRemovedFromProduct` | bool | omitted = inherit | No | **SQL Server and PostgreSQL.** Table tier, as above. See [DropStatisticsRemovedFromProduct](configuration.md#dropstatisticsremovedfromproduct). |
| `DropIndexesRemovedFromProduct` | bool | omitted = inherit | No | Table tier, as above. See [DropIndexesRemovedFromProduct](configuration.md#dropindexesremovedfromproduct). |
| `PreventDrop` | bool | `false` | No | Protects this table from drop-by-absence, and the protection is sticky: it is recorded in SchemaSmith's ownership tracking, so a protected table later removed from the package is skipped rather than dropped. Set it `false` and deploy while the table is still in the package to clear the protection before an intended removal. See [PreventDrop](configuration.md#preventdrop). |
| `RebuildPolicy` | object | omitted = inherit | No | Overrides the template, product and environment policy for this table; the nearest declared policy wins whole, so a policy here does not pick up fields it omits from a higher level. Carried forward from the existing file on re-extraction. See [RebuildPolicy](configuration.md#rebuildpolicy). |
| `OnlineApply` | string | omitted = inherit | No | `Off`, `Prefer` or `Require` (any casing), overriding the environment's `OnlineApply` for this table: `Off` runs the plain statements, `Prefer` uses the engine's online or instant form where the version and edition allow it and the plain form otherwise, `Require` uses the online form or refuses the deploy, naming the statement. Carried forward from the existing file on re-extraction. See [OnlineApply](configuration.md#onlineapply). |
| `Extensions` | object | `null` | No | Open metadata bag. See [Custom Properties](custom-properties.md). |

The `ShouldApplyExpression` field appears on **tables, columns, indexes, foreign keys, check constraints, indexed views, materialized views, data deliveries**, and several platform-specific components. Wherever it appears, it works the same way: the engine resolves tokens, runs the expression against the target database, and when the result is false leaves the component out of this deploy. A component left out is not declared on that database, so one that does not exist is not created, and one that already exists is removed as if it had been deleted from the package -- a table, column or index the product owns is dropped under its `Drop…RemovedFromProduct` flag. A gated-off data delivery is simply not run. See [A gate that turns off an existing object](schemaquench.md#a-gate-that-turns-off-an-existing-object).

### Renames with OldName

A rename is the one change a diff cannot infer: a table or column that disappears under one name and appears under another looks exactly like a drop and an add. `OldName` is how you tell SchemaSmith it is the same object. Set it on the table (`"OldName": "[Customer]"`) or on the column, deploy everywhere, then take it out.

**What runs.** The rename is the engine's own statement:

| Engine | Table | Column |
|---|---|---|
| SQL Server | `EXEC sp_rename 'schema.old', 'new'` | `EXEC sp_rename 'schema.table.old', 'new', 'COLUMN'` |
| PostgreSQL | `ALTER TABLE schema.old RENAME TO new` | `ALTER TABLE schema.table RENAME COLUMN old TO new` |
| MySQL, MariaDB | `RENAME TABLE old TO new`, every table rename in the deploy folded into one statement | `ALTER TABLE t RENAME COLUMN old TO new` on MySQL 8.0 and MariaDB 10.5.2 and later. Below that, `CHANGE COLUMN old new <current definition>`, which carries the column's current type, character set, nullability, generation and auto-increment; its default, `INVISIBLE` and `ON UPDATE` are put back under the new name by the same deploy's column pass |

**When it runs.** Renames are the first thing the table pass does after the ownership check: before new tables are created, before columns are added, altered or dropped, and before any `Drop…RemovedFromProduct` pass looks at the table. A renamed table or column is therefore never seen as "removed" -- by the time drop-by-absence runs, it already carries its new name -- and the ownership record follows the table, so it stays the product's under its new name. `--WhatIf` runs none of the renames. On SQL Server and PostgreSQL it prints the rename statements; on MySQL and MariaDB it prints each table rename as its own `RENAME TABLE` and describes each column rename (`Rename column … to … on …`) instead of printing its `ALTER TABLE`.

**When both names exist.** A rename fires only when the old name exists and the new one does not. If an object already exists under the new name, nothing is renamed and the deploy converges that object; the one still under the old name is then simply an object the package does not declare. On SQL Server and PostgreSQL the ordinary drop-by-absence rules then apply to it -- `DropTablesRemovedFromProduct` for a table SchemaSmith owns, `DropColumnsRemovedFromProduct` for a column. On MySQL and MariaDB a column that a declared column names as its `OldName` is never dropped by absence. If neither name exists, the object is created under the new name. An `OldName` left in the package after the rename has deployed is harmless: the old name no longer exists, so there is nothing to rename.

**Case-only spellings.** On MySQL and MariaDB, a column the server holds under a spelling that differs from the package's only in case is renamed to the package's spelling, with or without `OldName`, so the package and the catalog agree on the next extraction.

**Dependents on MySQL.** MySQL refuses to rename a column that a functional index key part or a generated column's expression reads. A functional index the package declares is dropped ahead of the rename and rebuilt over the new name by the index pass; a generated column the package declares is re-stated over the new name in the same `ALTER TABLE` as the rename. One the package does not declare cannot be put back, so the deploy stops before renaming anything and names it: `A column rename would break index <table>.<name>, which the package does not declare. Declare it in the table's JSON, or drop it in a Before script.` (`column` in place of `index` for a generated column). MariaDB rewrites both dependents itself, so nothing is taken down there. MySQL also refuses to rename a column its partitioning expression uses (error 3855, from 8.0.17); `--Validate` reports that first as `SS-PART-009`, an error, or a warning when the product's `MinimumVersion` is below 8.0.

**Ownership first.** The check that a table belongs to this product runs before the rename pass, and it looks the table up under `OldName` when nothing exists under the new name yet. A table another product owns is refused as it stands -- not renamed and converged first.

---

## Platform-Specific Table Properties

Each platform's table definition extends the shared properties with engine-specific fields.

### SQL Server (`SqlServerTable`)

| Property | Type | Default | Description |
|---|---|---|---|
| `Schema` | string | `"dbo"` | Database schema. Use bracket notation in extracted files (e.g., `"[Production]"`). |
| `CompressionType` | string | `"NONE"` | Data compression: `"NONE"`, `"ROW"`, `"PAGE"`, or `"MIXED"` to leave the live compression as it is. A columnstore index left unset means `"COLUMNSTORE"`. On a partitioned table or index one value applies to every partition, and a deploy rebuilds only the partitions that differ from it; SchemaTongs writes `"MIXED"` when the partitions are compressed differently. |
| `XmlCompression` | bool | `false` | **SQL Server 2022+.** Compresses XML column data in place. Independent of `CompressionType` — a table can carry both. **Deployable from 2022; readable where the server reports `sys.partitions.xml_compression`** — SQL Server 2025, and 2022 from CU26 (2022 CU25 does not have the column). Where the server cannot report it, SchemaSmith applies the setting and cannot read it back: SchemaTongs carries the declared value forward from the package it is refreshing rather than dropping it, and drift is not re-evaluated there — the setting is applied at create. Where it can, it round-trips and converges normally. Below 2022 the clause is suppressed and reported through `UnsupportedFeaturePolicy`. |
| `IsTemporal` | bool | `false` | When `true`, SchemaQuench manages the table as system-versioned temporal: emits `ALTER TABLE ... SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = <Schema>.<Name>_Hist))` and protects the period columns from drop detection. They are `ValidFrom` / `ValidTo` unless the package declares its own (see [SQL Server column extras](#sql-server-column-extras)). When toggled back to `false`, SchemaQuench emits `SET (SYSTEM_VERSIONING = OFF)`. When the history table (`<Name>_Hist` in the same schema, unless `HistoryTableSchema` / `HistoryTableName` say otherwise) does not exist, SQL Server creates it as versioning is turned on, with the versioned table's columns. To control its indexes, compression or filegroup, declare it as a sibling table JSON in your package, or create it in a Before script, before the `IsTemporal=true` table is quenched. |
| `XmlIndexes` | array | `[]` | XML index definitions. See [XML Indexes (SQL Server)](#xml-indexes-sql-server). |
| `SpatialIndexes` | array | `[]` | Spatial index definitions. See [Spatial Indexes (SQL Server)](#spatial-indexes-sql-server). |
| `JsonIndexes` | array | `[]` | JSON index definitions (SQL Server 2025). See [JSON Indexes (SQL Server)](#json-indexes-sql-server). |
| `Statistics` | array | `[]` | Custom statistics definitions. See [Statistics (SQL Server / PostgreSQL)](#statistics-sql-server--postgresql). |
| `FullTextIndex` | object or array | `null` | Full-text index on the table -- a single definition, or an array of conditional variants. See [Full-Text Index (SQL Server)](#full-text-index-sql-server). |
| `UpdateFillFactor` | bool | `false` | When `true`, index fill factors on this table are updated to match JSON definitions during quench. |
| `EnableCDC` | bool | | `true` enables change data capture on the table; `false` disables it, which drops its capture instances and their history. Leaving it out leaves the table's CDC as it is, so capture enabled outside the package survives a deploy. Changing a tracked table's columns rotates to a new capture instance rather than discarding history -- see [Change Data Capture (SQL Server)](#change-data-capture-sql-server). |
| `CdcFilegroup` | string | | The filegroup this table's CDC change table goes on; overrides the template's `CdcFilegroup`. Only meaningful with `EnableCDC` (`--Validate` warns `SS-CDC-001` otherwise). See [Where change tables go](#where-change-tables-go). |
| `CdcSupportsNetChanges` | bool | | Whether this table's capture instance supports net changes (`@supports_net_changes`); overrides the template's value. `true` needs a primary key, or a `CdcIndexName`. Only meaningful with `EnableCDC` (`--Validate` warns `SS-CDC-001` otherwise). See [Net changes](#net-changes). |
| `CdcIndexName` | string | | The unique index this table's capture instance identifies rows by (`@index_name`), instead of the primary key. Must name one of the table's declared unique indexes, over `NOT NULL` columns (`--Validate` reports `SS-CDC-002` otherwise). Only meaningful with `EnableCDC` (`SS-CDC-001`). See [Identifying rows](#identifying-rows). |
| `EnableChangeTracking` | bool | | When `true`, the table is enabled for SQL Server change tracking; `false` disables it; left out, the table's tracking is left as it is. Requires Change Tracking enabled on the database -- see [Change Tracking (SQL Server)](#change-tracking-sql-server). Unrelated to the full-text index option also spelled `ChangeTracking`. |
| `TrackColumnsUpdated` | bool | `false` | Only meaningful with `EnableChangeTracking`. When `true`, change tracking records **which columns** changed, not merely that the row did, at the cost of extra tracking storage. |
| `FileGroup` | string | `null` | Filegroup the table is stored on, as a **name only** -- never a file path, so the package stays portable across environments. **Leave it unset and SchemaSmith does not manage placement at all** — the table is created wherever SQL Server would put it, and an existing table is left exactly where it is, including on a filegroup someone placed it on by hand. SchemaSmith does not create filegroups: if the named one does not exist on the target the deploy fails. Moving an existing table to a different filegroup is a rebuild, so a declared name that differs from where the table already lives also fails -- migrate it manually. Removing the property again does not move anything back; it just stops SchemaSmith checking placement. Create filegroups in a migration script, supplying environment-specific paths through [script tokens](script-tokens.md). |
| `FileStreamFileGroup` | string | `null` | The table's `FILESTREAM_ON` filegroup, as a **name only**. `null` means the database's default FILESTREAM filegroup. Effectively immutable -- SQL Server refuses to reassign a table that already has one, so a declared name differing from the deployed one fails rather than being ignored. See [FILESTREAM (SQL Server)](#filestream-sql-server). |
| `TextImageFileGroup` | string | `null` | The table's `TEXTIMAGE_ON` filegroup -- where large-object data lands -- as a **name only**. `null` means the default. Large-object columns are `text`, `ntext`, `image`, `xml`, and the `(MAX)` types; **a FILESTREAM column does not count**. Declaring it on a table with no large-object column is refused by name, because SQL Server rejects `TEXTIMAGE_ON` outright there (error 1709). Create-time only, like the other two placement clauses: a declared name that differs from the deployed one fails rather than being ignored. |
| `PartitionScheme` | string | `null` | Partition scheme the table is stored on, as a **name only**: the deploy does not create a scheme from the table. SchemaTongs writes the source's functions and schemes to `Prerequisites/PartitionSchemes.sql`, which creates one only where it is missing, so an extracted package deploys to an empty database; a scheme that exists is left as it is, boundaries and all, and the filegroups it names must exist. Declared together with `PartitionColumn`; one without the other is refused, because `ON <scheme>` needs the column the function is applied to. Cannot be combined with `FileGroup`: a table lives on one data space. A declared scheme that does not exist on the target fails by name before any DDL runs. **Applied when the table is created; a change on a deployed table is refused** — moving a table onto, off, or between schemes rewrites every row, and comparing two layouts cannot tell you whether a `SPLIT` or a `MERGE` was intended. Leave it unset and SchemaSmith does not manage partitioning at all, so a table someone partitioned by hand is left exactly as it is. |
| `PartitionColumn` | string | `null` | The column the partition function is applied to. One column — SQL Server partitions on a single column. Declared with `PartitionScheme` or not at all. |
| `GraphType` | string | `null` | `"Node"` or `"Edge"` creates the table `AS NODE` / `AS EDGE`. `null` or `"None"` is an ordinary table. **Create-time only** -- SQL Server has no `ALTER` that converts a table to or from a graph table, so changing this on a deployed table is refused rather than attempted. Requires SQL Server 2017; below that the table deploys as an ordinary one and the change is reported through `UnsupportedFeaturePolicy`. The graph pseudo-columns SQL Server adds are never extracted and never dropped. |
| `EdgeConstraints` | array | `[]` | **SQL Server 2019+, edge tables only.** Each `{ "Name", "Clauses": [ { "FromTable", "ToTable" } ], "DeleteAction" }` deploys `CONNECTION (from TO to, ...) ON DELETE action`: which node tables the edges may connect, and whether deleting a connected node deletes its edges (`"CASCADE"`) or is refused (`"NO ACTION"`, the default). A clause table is schema-qualified (`[dbo].[Person]`) or bare, meaning the edge table's own schema. The clauses are a set, so their order never counts as a change; a changed clause or action drops and re-creates the constraint, and one that leaves the package is dropped under `DropForeignKeysRemovedFromProduct`. Below 2019 the edge table deploys without it per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). `--Validate` stops one on a table that is not an edge table (`SS-TBL-003`) and warns when a clause names a table the package does not declare as a node (`SS-TBL-004`). |
| `Ledger` | string | `null` | `"AppendOnly"` or `"Updatable"` creates a tamper-evident ledger table. `null` or `"Off"` is an ordinary table. Cannot be combined with `IsTemporal` -- a ledger table manages its own history, and SQL Server reports it as non-temporal. Requires SQL Server 2022; below that the table deploys as an ordinary one and the change is reported through `UnsupportedFeaturePolicy`. **Close to permanent:** there is no `ALTER` to or from a ledger table, and `DROP` does not remove one -- SQL Server retains it under a generated name -- so changing this on a deployed table is refused. |
| `LedgerView` | object | `null` | With `Ledger`, the ledger view's `Schema` and `Name` and the names of its four columns: `TransactionIdColumn`, `SequenceNumberColumn`, `OperationTypeColumn`, `OperationTypeDescColumn`. A member left out is the engine's default (`<table>_Ledger` in the table's schema, `ledger_transaction_id` and so on). See [ledger columns](#sql-server-column-extras). |
| `HistoryTableSchema` | string | `null` | Schema of the temporal history table when `IsTemporal` is `true`. `null` means the same schema as the versioned table. |
| `HistoryTableName` | string | `null` | Name of the temporal history table when `IsTemporal` is `true`. `null` means `<Name>_Hist`. Pointing an existing temporal table at a *different* history table is not something SchemaQuench performs. |
| `HistoryRetentionPeriod` | string | `null` | Retention for the temporal history table, as the SQL Server token (e.g. `"5 YEARS"`, `"90 DAYS"`, `"INFINITE"`). `null` leaves retention unmanaged. |
| `MemoryOptimized` | bool | `false` | Creates the table in the In-Memory OLTP engine (`MEMORY_OPTIMIZED = ON`) instead of on disk. The database must already have a `MEMORY_OPTIMIZED_DATA` filegroup and the server must support In-Memory OLTP; SchemaSmith creates neither and **fails by name rather than degrading** — see [Memory-Optimized Tables](#memory-optimized-tables-sql-server). **Create-time only:** SQL Server has no `ALTER` that moves a table into or out of the memory-optimized engine, so changing this on a deployed table is refused rather than attempted. |
| `Durability` | string | `"SCHEMA_AND_DATA"` | `"SCHEMA_AND_DATA"` keeps both the schema and the rows across a restart; `"SCHEMA_ONLY"` keeps the schema and discards every row — genuinely useful for staging and session tables, and genuine data loss if you reach for it by accident. Only meaningful with `MemoryOptimized`. Omitted or blank becomes `SCHEMA_AND_DATA`, and the value is upper-cased before use. **Create-time only** — there is no `ALTER` for a memory-optimized table's durability, so a change is refused. |

### PostgreSQL (`PostgreSqlTable`)

| Property | Type | Default | Description |
|---|---|---|---|
| `Schema` | string | `"public"` | Database schema, written bare (`"sales"`). |
| `Statistics` | array | `[]` | Extended statistics definitions. |
| `ExcludeConstraints` | array | `[]` | Exclusion constraint definitions. See [Exclude Constraints (PostgreSQL)](#exclude-constraints-postgresql). |
| `RowLevelSecurity` | bool | `false` | Enables row-level security on the table. **On its own this denies everything:** a table with row-level security enabled and no policy returns no rows to anyone but its owner, so pair it with `Policies`.
| `Policies` | array | `[]` | Row-level security policy definitions. See [Row-Level Security Policies (PostgreSQL)](#row-level-security-policies-postgresql). |
| `ForceRowLevelSecurity` | bool | `false` | When `true`, row-level security is enforced even for the table owner. |
| `AccessMethod` | string | `null` | Storage access method (e.g., `"heap"`). |
| `PersistenceType` | string | `null` | Persistence override (e.g., `"UNLOGGED"`, `"TEMPORARY"`). |
| `ReplicaIdentity` | string | `null` | `REPLICA IDENTITY` for logical replication: `"DEFAULT"`, `"FULL"`, `"NOTHING"` or `"INDEX"`. **On a table that belongs to a publication this decides whether `UPDATE` and `DELETE` are permitted at all** — PostgreSQL refuses both when there is no usable identity. Omit to leave the server's current setting alone; extraction emits it only for a table that is not at `DEFAULT`. |
| `Tablespace` | string | `null` | The tablespace the table's data lives on. Omitting it means placement is **not managed** — it does **not** declare the database default, so a table a DBA placed by hand is left alone. Create-time only: moving an existing table rewrites it under an `ACCESS EXCLUSIVE` lock, so a declared tablespace that differs from where the table already lives is refused by name rather than performed — except in a [table rebuild](configuration.md#what-a-rebuild-costs), which rewrites the table anyway and creates it on the declared tablespace. A partitioned table is the exception: it holds no rows, and its tablespace is only where new partitions go, so a declared one is set and the partitions already there stay where they are. A declared tablespace that does not exist -- on a table, an index, an exclusion constraint or a materialized view -- refuses the deploy before any change, naming what declares it. |
| `ReplicaIdentityIndex` | string | `null` | Names the unique index backing `ReplicaIdentity: "INDEX"`. The index must be unique, non-partial and over `NOT NULL` columns. Applied after indexes are created, so it works on a table's first deploy. |
| `UpdateFillFactor` | bool | `false` | Enables fill-factor reconciliation for this table. |
| `FillFactor` | short (0--100) | `0` | Table fill factor. `0` means use the server default. |
| `Partitioning` | object | `null` | Declarative partitioning: the key and the partitions. See [Partitioning (PostgreSQL)](#partitioning-postgresql). Leave it unset and SchemaSmith does not manage partitioning, so a table someone partitioned by hand is left as it is. |

**A name with a double quote in it.** PostgreSQL allows `"` inside a name, and so does SchemaSmith: write the name as it is in a `Name` property (`"Name": "Or\"ders"` in JSON). Inside a comma-separated list (`IndexColumns`, a foreign key's `Columns` and `RelatedColumns`, `StatisticsColumns`), write such a name quoted, with its inner quotes doubled (`"\"La\"\"bel\""` for the column `La"bel`), because a bare quote there cannot be told from the start of a quoted name. Extraction writes it that way. Expressions (`FilterExpression`, check constraints, a materialized view's `Definition`) are SQL, and take the name the way PostgreSQL does.

### MySQL (`MySqlTable`)

| Property | Type | Default | Description |
|---|---|---|---|
| `Engine` | string | `"InnoDB"` on create | Storage engine. A new table is created `InnoDB` when it is omitted; an existing table's engine is then left as it is. |
| `RowFormat` | string | `null` | Row format: `"Dynamic"`, `"Compact"`, `"Compressed"`, `"Redundant"` or `"Fixed"`, in any casing. |
| `CharacterSet` | string | `null` | Default character set for the table. |
| `Collation` | string | `null` | Default collation for the table. |
| `Comment` | string | `null` | **Deprecated** alias of the shared `Description`. Still deploys; `--Validate` reports it (`SS-DESC-002`), and SchemaTongs writes `Description`. |
| `AutoIncrementValue` | ulong | `null` | Initial auto-increment seed value. Applied at quench time using set-if-higher semantics: the seed is only raised, never lowered (MySQL clamps a below-current value to max+1, so skipping the statement avoids phantom DDL on every quench). |
| `FullTextIndexes` | array | `[]` | Full-text index definitions (MySQL supports multiple per table). See [Full-Text Indexes (MySQL)](#full-text-indexes-mysql). |
| `Compression` | string | `null` | **MySQL only.** InnoDB transparent page compression: `"zlib"`, `"lz4"` or `"none"`. Cannot be combined with `RowFormat: "COMPRESSED"` — MySQL refuses that with error 1031, and `--Validate` reports `SS-CO-001` first. Applied when the table is created, and a changed value is applied to an existing table; existing pages keep their compression until the table is rebuilt. Omitted leaves it as it is. A server whose data directory cannot punch holes creates it uncompressed under the [unsupported-feature policy](schemaquench.md#mysql--mariadb). MariaDB spells this `PageCompressed`. |
| `KeyBlockSize` | int | `null` | InnoDB compressed-page size in KB (1, 2, 4, 8, 16). Only meaningful with `RowFormat: "COMPRESSED"`. A changed value rebuilds the existing table; omitted leaves it as it is. |
| `Encryption` | string | `null` | **MySQL only.** InnoDB at-rest tablespace encryption: `"Y"` or `"N"`. Unset means SchemaSmith does not manage encryption, so a tablespace someone encrypted by hand is left as it is. **Converges both ways** — unlike the placement properties below, turning encryption on or off rebuilds the tablespace in place without discarding anything, so there is no data-loss direction to refuse. There is no version gate: a server with no keyring plugin rejects the statement with its own error, which is server configuration rather than a version floor. MariaDB uses `Encrypted` instead. |
| `DataDirectory` | string | `null` | The filesystem directory the table's data file is placed in (InnoDB `DATA DIRECTORY`). MySQL additionally requires the directory to be listed in the server's `innodb_directories`. **Applied at create; a move is refused by name** — MySQL and MariaDB cannot relocate a table's data file in place, so a declared directory that differs from the deployed one stops the run rather than being silently ignored. **The refusal fires under `--WhatIf` too**, because there is no safe preview of a change that cannot be made. Unset means placement is unmanaged, not "has none". |
| `Tablespace` | string | `null` | **MySQL only.** The general tablespace the table is placed in. Same posture as `DataDirectory` — applied at create, a move refused by name, unset means unmanaged. MariaDB has no general tablespaces. |
| `Partitioning` | object | `null` | How the table is partitioned. See [Partitioning (MySQL / MariaDB)](#partitioning-mysql--mariadb). Leave it unset and SchemaSmith does not manage partitioning at all, so a table someone partitioned by hand is left exactly as it is. |

### Generated invisible primary keys (MySQL)

From MySQL 8.0.30 a server with `sql_generate_invisible_primary_key` on gives every table created without a primary key
one of its own: an invisible `my_row_id BIGINT UNSIGNED AUTO_INCREMENT` column and a primary key over it. That key is the
server's, not your package's, so SchemaSmith treats it the way the server does:

- **SchemaTongs leaves it out.** The table is extracted with the columns and indexes you would have written. (If
  `show_gipk_in_create_table_and_information_schema` is off, MySQL hides it anyway.)
- **A deploy leaves it alone.** It is not dropped as a column the package no longer declares, even with
  `DropColumnsRemovedFromProduct`.
- **Declaring a primary key replaces it.** When the package gives the table a primary key of its own, `my_row_id` is
  dropped in the same statement that adds the declared key, which is the only form MySQL accepts. That holds when the
  generated key is hidden from the catalog too.

A `my_row_id` column you declare yourself is yours and is managed like any other column. One thing the server refuses
outright with this setting on: a table that declares an `AUTO_INCREMENT` column but no primary key cannot be created
(error 4109, "Auto-increment column already exists"). Declare the auto-increment column as the primary key.

### MariaDB (`MariaDbTable`)

MariaDB tables carry every MySQL property above, plus the ones below for features MySQL has no equivalent for.

| Property | Type | Default | Description |
|---|---|---|---|
| `Engine` | string | `"InnoDB"` on create | Storage engine. A new table is created `InnoDB` when it is omitted; an existing table's engine is then left as it is. |
| `RowFormat` | string | `null` | Row format: `"Dynamic"`, `"Compact"`, `"Compressed"`, `"Redundant"`, `"Fixed"`, or `"Page"` for an Aria table, in any casing. |
| `CharacterSet` | string | `null` | Default character set for the table. |
| `Collation` | string | `null` | Default collation for the table. |
| `Comment` | string | `null` | **Deprecated** alias of the shared `Description`. Still deploys; `--Validate` reports it (`SS-DESC-002`), and SchemaTongs writes `Description`. |
| `AutoIncrementValue` | ulong | `null` | Initial auto-increment seed value. Applied at quench time using set-if-higher semantics: the seed is only raised, never lowered (MariaDB clamps a below-current value to max+1, so skipping the statement avoids phantom DDL on every quench). |
| `FullTextIndexes` | array | `[]` | Full-text index definitions (MariaDB supports multiple per table). See [Full-Text Indexes (MySQL)](#full-text-indexes-mysql). |
| `IsSystemVersioned` | bool | `false` | The table keeps its own row history (`WITH SYSTEM VERSIONING`, MariaDB 10.3+). **Deployed, not just extracted:** a new table is created `WITH SYSTEM VERSIONING`, and an existing ordinary table that starts declaring it converges through `ALTER TABLE … ADD SYSTEM VERSIONING`. Detected from `INFORMATION_SCHEMA.TABLES.TABLE_TYPE`, which answers for both authoring forms. **Removing it is refused by name** — MariaDB's `DROP SYSTEM VERSIONING` purges the accumulated row history rather than switching the attribute off, so SchemaSmith stops instead, and **the refusal fires under `--WhatIf` too**. Extraction only writes the property when it is true, so that refusal reaches you only after a deliberate hand-edit. Requires MariaDB 10.3; below that, and on MySQL at any version, the clause is dropped and the degrade is reported through [`Target:UnsupportedFeaturePolicy`](configuration.md). |
| `Encrypted` | bool | `false` | **MariaDB only.** InnoDB at-rest tablespace encryption (`ENCRYPTED=YES`). MySQL uses the `Encryption` string instead. **Converges both ways** — toggling it rebuilds the tablespace in place and discards nothing, so neither direction is refused. A server with no encryption plugin configured rejects the statement with its own error. |
| `EncryptionKeyId` | int | `null` | **MariaDB only.** The encryption key to use (`ENCRYPTION_KEY_ID`). Only meaningful alongside `Encrypted`. |
| `Periods` | array | `[]` | Application-time period definitions (`PERIOD FOR`). See the MariaDB period notes. |
| `DropPeriodsRemovedFromProduct` | bool | `null` | Overrides the environment-level flag for this table. Defaults **off**, unlike the other drop-by-absence flags. |
| `PageCompressed` | bool | `false` | **MariaDB only.** InnoDB page compression — MariaDB's equivalent of MySQL's `Compression`, which it does not support. Cannot be combined with `RowFormat: "COMPRESSED"` (errno 140); `--Validate` reports `SS-CO-001`. `true` turns it on for an existing table; `false` or omitted never turns it off, so to uncompress a table, alter it yourself. |
| `PageCompressionLevel` | int | `null` | **MariaDB only.** Compression level 1–9. Ignored unless `PageCompressed` is set, which `--Validate` reports as `SS-CO-002`. A changed level is applied to an existing table. |

#### MariaDB columns (`MariaDbColumn`)

MariaDB columns carry every MySQL column property, plus:

| Property | Type | Default | Description |
|---|---|---|---|
| `WithoutSystemVersioning` | bool | `false` | Excludes this column from the row history of a system-versioned table: an `UPDATE` touching only this column writes no history row. Typically used for a large or high-churn column whose history is not worth keeping. **Meaningless unless the table is system-versioned** — MariaDB accepts the clause on an ordinary table and silently discards it, so `--Validate` reports `SS-SV-001` rather than letting it look applied. Changing it on a deployed column is an `ALTER`, so it needs `SystemVersioningAlterHistory: "KEEP"`. Requires MariaDB 10.3.4+; below that the clause is suppressed and the column deploys ordinarily. |
| `CheckExpression` | string | | A column-level check, deployed on the column definition and named after the column, as MariaDB names one. See [Check Constraints](#check-constraints) for how it round-trips and why a `CheckConstraints` entry named like a column is refused (`SS-CHK-002`). |
| `GeneratedAlways` | string | | `RowStart` or `RowEnd`, on a table with `IsSystemVersioned`: the column is the engine's `ROW START` or `ROW END`. Declare both, as `TIMESTAMP(6)` (or `BIGINT UNSIGNED` for transaction-precise history), and the pair becomes `PERIOD FOR SYSTEM_TIME`; `Invisible` hides one. Left out, the table has MariaDB's hidden `row_start` / `row_end`. See [explicit system-time columns](#explicit-system-time-columns-mariadb). |

### Explicit system-time columns (MariaDB)

MariaDB adds a versioned table's `ROW END` column to every unique key itself, so `PRIMARY KEY (Id)` is stored as `(Id, re)`. A key declared without it compares equal to that, and SchemaTongs writes it without. A table created by the package takes the declared columns on every version with system versioning. A table that already has the hidden pair takes them from MariaDB 11.7, when `SystemVersioningAlterHistory` is `KEEP`, because adding them rewrites the stored history; without `KEEP` the deploy prints a warning and leaves the table as it is. MariaDB adds them visible whatever is declared and cannot change that afterwards, so the deploy says so. Below 11.7 the table keeps its hidden pair and a downgrade is recorded. The columns are the engine's: they are never altered, reordered or dropped by absence.

### Minimal example (PostgreSQL)

```json
{
  "Name": "region",
  "Schema": "public",
  "Columns": [
    { "Name": "region_id",          "DataType": "INTEGER", "Nullable": false },
    { "Name": "region_description", "DataType": "VARCHAR(50)", "Nullable": false }
  ],
  "Indexes": [
    {
      "Name": "pk_region",
      "PrimaryKey": true,
      "Unique": true,
      "IndexColumns": "region_id"
    }
  ]
}
```

### Minimal example (MySQL)

```json
{
  "Name": "region",
  "Engine": "InnoDB",
  "Columns": [
    { "Name": "region_id",          "DataType": "INT",          "Nullable": false },
    { "Name": "region_description", "DataType": "VARCHAR(50)", "Nullable": false }
  ],
  "Indexes": [
    {
      "Name": "PRIMARY",
      "PrimaryKey": true,
      "Unique": true,
      "IndexColumns": "region_id"
    }
  ]
}
```

---

## Columns

Every entry in the `Columns` array defines one column. The shared shape is small; platform-specific column subclasses add fields where the engine genuinely differs.

### Shared column properties

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Column name. |
| `DataType` | string | | Platform-appropriate data type with precision/scale/length. SQL Server: `NVARCHAR(50)`, `INT IDENTITY(1,1)`. PostgreSQL: `VARCHAR(50)`, `INTEGER` (an identity is declared in `Generated`). MySQL: `VARCHAR(50)`, `INT` (auto-increment is `AutoIncrement`). |
| `Nullable` | bool | `false` | Whether the column allows NULL. A column in the primary key deploys NOT NULL whatever this says, with a warning (`SS-COL-008` in `--Validate`). |
| `Default` | string | | Default constraint expression -- e.g., `"getdate()"` (SQL Server), `"now()"` (PostgreSQL), `"CURRENT_TIMESTAMP"` (MySQL). |
| `Description` | string | | The column's description: `MS_Description` on SQL Server, `COMMENT ON COLUMN` on PostgreSQL, the column `COMMENT` on MySQL and MariaDB. See [Descriptions](#descriptions). |
| `ShouldApplyExpression` | string | | Conditional inclusion. See [Conditional Application](#conditional-application). |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `OldName` | string | | Previous column name. When set and a column of that name exists where the declared one does not, it is renamed before any column is added, altered or dropped. Clear after the rename has deployed everywhere. See [Renames with OldName](#renames-with-oldname). |
| `Extensions` | object | `null` | Custom metadata for this column. See [Custom Properties](custom-properties.md). |


### `DataType` is passed through, not validated

`DataType` is free text. SchemaSmith does not keep a list of type names — it hands what you wrote to the engine, which is what lets you use any type the engine accepts, including ones newer than your copy of SchemaSmith. `IDENTITY` and `ROWGUIDCOL` ride the same string for the same reason.

The trade is worth knowing before it surprises you:

> **Warning:** A type that the target's engine version does not have fails with the **engine's own error**, not a SchemaSmith message. Declaring `UUID` against MariaDB 10.6 gets you `Unknown data type: 'UUID'`. Version-*gated features* degrade politely through [`UnsupportedFeaturePolicy`](schemaquench.md); types do not, because SchemaSmith has no list to check them against.

Types this affects in practice: MariaDB `UUID` (10.7+), MySQL `VECTOR` (9.0+), SQL Server native `json` (2025+), and vector types generally.

**If your fleet straddles the version**, gate the declaration rather than hoping: put the newer form behind a [`ShouldApplyExpression`](#conditional-application) so only targets that can take it receive it. That is the supported answer, and it works for any type, including ones added after this page was written.

### SQL Server column extras

`CheckExpression`, `ComputedExpression`, `Persisted`, `Sparse`, `IsColumnSet`, `Collation`, `DataMaskFunction`, `AnsiPadding`, `GeneratedAlways`, `Hidden`, `FileStream` (see [FILESTREAM (SQL Server)](#filestream-sql-server)). Identity is part of the `DataType` string (`INT IDENTITY(1,1)`); `ROWGUIDCOL` likewise (`UNIQUEIDENTIFIER ROWGUIDCOL`).

`DataType` accepts SQL Server's synonyms, and a column declared with one is not changed again on the next deploy: `INTEGER`, `DEC`, `DOUBLE PRECISION`, `ROWVERSION`, `CHARACTER`/`CHARACTER VARYING`/`CHAR VARYING`, `BINARY VARYING`, `NCHAR VARYING`, `NATIONAL TEXT`, and the `NATIONAL CHAR`/`NATIONAL CHARACTER` forms with or without `VARYING`. A bare `CHAR`, `VARCHAR`, `NCHAR`, `NVARCHAR`, `BINARY` or `VARBINARY` means length 1, a bare `DECIMAL` or `NUMERIC` means `(18, 0)`, and `FLOAT(1)` to `FLOAT(24)` is `REAL`. `SYSNAME` and `NVARCHAR(128)` are the same type, so a column declared one way and built the other is left alone; a declared `SYSNAME` is created as `sysname`, and nullability is still compared on its own (`sysname` only defaults to `NOT NULL`).

A change to a column's definition and a change to one of its options (`ROWGUIDCOL`, `NOT FOR REPLICATION`, `DataMaskFunction`) are applied in separate statements, in one deploy. A mask or `ROWGUIDCOL` the package keeps survives a definition change: SQL Server drops a mask with the old definition and will not alter a `ROWGUIDCOL` column, so the deploy takes the option off, alters the column, and puts it back. An option change on its own is metadata: the indexes, keys, defaults, checks and statistics over the column stay in place. The one exception is a mask under a computed column or a schema-bound module that reads the column, which SQL Server refuses; the computed column comes off and goes back, and the module is handled as for any other column change.

A bound rule or default (`sp_bindrule` / `sp_bindefault`, deprecated since SQL Server 2005) is not part of the package. SchemaTongs writes the column without it and logs a warning naming the rule or default, so a package extracted from such a table still deploys; a column's own `Default` constraint is unaffected.

`IsColumnSet: true` declares `COLUMN_SET FOR ALL_SPARSE_COLUMNS` -- an XML column that aggregates the table's sparse columns. Available at the SQL Server 2008 floor, alongside `Sparse`. Adding a column set and the sparse columns it aggregates together in one deploy always works, whether the table is new or already exists. **Known limitation:** converting an *already-deployed* plain column into a column set in the same deploy that also introduces a brand-new sparse column is not supported -- the new sparse column commits before the conversion runs, and SQL Server refuses a column set on a table that already has a sparse column. The conversion works on its own (no new sparse columns in the same deploy, and none pre-existing on the table); combined with a new sparse column, it fails with SQL Server's own error.

`BackfillExistingRows: true` populates rows that are **already in the table** when the column is added, using its
`Default`. SQL Server leaves those rows `NULL` when a *nullable* column with a default is added -- a `NOT NULL`
column is backfilled anyway -- so this is the setting that makes "new nullable column, existing rows get the
default" authorable. It requires `Default`; without one there is no value to apply and `--Validate` reports
`SS-COL-001`. It has no effect when the column is created as part of a new table, since there are no existing rows.

> **Note:** This is a SQL Server difference, not a general one. PostgreSQL, MySQL and MariaDB backfill the default
> on `ADD COLUMN` already, so the setting exists only here.

`AnsiPadding: false` creates a `char`, `varchar`, `binary` or `varbinary` column under `SET ANSI_PADDING OFF`, so
trailing blanks (trailing zeros in a binary column) are trimmed when a value is stored. SchemaTongs writes it for each
such column it finds unpadded and leaves it out otherwise. Leaving it out leaves an existing column's padding as it
is, and creates a new column padded; `true` pads a column that is currently unpadded. It is ignored on every other
type: `nchar` and `nvarchar` are always padded, and the rest have nothing to pad. It is ignored on a ledger table too:
SQL Server pads every column of one whatever `ANSI_PADDING` says.

SQL Server pads a column whenever it is altered, so a change to a column declared `AnsiPadding: false` -- its length,
type, nullability or collation -- replaces it rather than altering it: a new column is added unpadded, the data is
copied across, and the old one is dropped. Its defaults and indexes are put back by the same deploy, and it moves
to the end of the table, as an identity removal does. A table with a [`RebuildPolicy`](configuration.md#rebuildpolicy)
that sets `OnOrderMismatch` treats that pending move as column-order drift, so the same deploy rebuilds the table
instead and the column stays where the package declares it.

> **Note:** Microsoft has deprecated `ANSI_PADDING OFF`. Use it to keep a legacy column as it is, not for new design.

**Period columns on a temporal table.** A table with `IsTemporal: true` and no period columns in its package gets
`ValidFrom` and `ValidTo DATETIME2(7)` when it is created, as it always has. To name them yourself, declare both, with
`GeneratedAlways` set to their role:

```jsonc
// two entries of the table's Columns array
{ "Name": "[SysStart]", "DataType": "DATETIME2(2)", "Nullable": false, "GeneratedAlways": "RowStart", "Hidden": true },
{ "Name": "[SysEnd]",   "DataType": "DATETIME2(2)", "Nullable": false, "GeneratedAlways": "RowEnd",   "Hidden": true }
```

The pair becomes `PERIOD FOR SYSTEM_TIME`, and the columns exist before the table's indexes are created, so an index
can name them. `Hidden: true` declares `HIDDEN`, which leaves the column out of `SELECT *` and of an `INSERT` without a
column list. On an existing table, a different name is applied with `sp_rename` (the history table follows it) and a
different `Hidden` with `ALTER COLUMN … ADD | DROP HIDDEN`, both in place. A different precision is not applied: SQL
Server refuses to alter a period column while the table is versioned, so the deploy leaves the column as it is and
prints a warning naming it with its live and declared types. Re-create the table to change it. An existing table whose
package does not declare its period columns keeps them as they are, whatever they are called. SchemaTongs writes the
pair only when it differs from the `ValidFrom` / `ValidTo` convention, so an existing package re-extracts unchanged.
`--Validate` stops a pair that is incomplete (`SS-TMP-001`), declares a role twice (`SS-TMP-002`), is on a table
without `IsTemporal` (`SS-TMP-003`), or is not `DATETIME2` (`SS-TMP-004`).

**Ledger columns and view.** A ledger table's four generated columns are declared the same way, by role:
`TransactionIdStart`, `TransactionIdEnd`, `SequenceNumberStart`, `SequenceNumberEnd`, each `BIGINT`. An append-only
table has only the two Start columns. A role you leave out takes the engine's name, such as
`ledger_start_transaction_id`, hidden. `LedgerView` names the view and its columns the same way.

```jsonc
// inside the table file
"Ledger": "Updatable",
"LedgerView": { "Name": "[AccountHistory]", "TransactionIdColumn": "[TxId]" },
"Columns": [
  { "Name": "[TxStart]", "DataType": "BIGINT", "Nullable": false, "GeneratedAlways": "TransactionIdStart", "Hidden": true }
]
```

On an existing ledger table, a declared column with another name is renamed with `sp_rename` and a different `Hidden`
is applied with `ALTER COLUMN … ADD | DROP HIDDEN`. A declared view name is applied with `sp_rename` too. SQL Server
cannot move the view to another schema or rename its columns, so the deploy leaves those as they are and prints a
warning naming each one. A table whose package declares no `LedgerView`, or leaves out a ledger column, keeps what it
has. SchemaTongs writes the columns and view members only where they differ from the engine's defaults, so an existing
package re-extracts unchanged. Below SQL Server 2022 the table deploys as an ordinary one without them. `--Validate`
stops a ledger column on a table that is not a ledger (`SS-LDG-001`), an End column on an append-only table
(`SS-LDG-002`), a role declared twice (`SS-LDG-003`), a `LedgerView` without `Ledger` (`SS-LDG-004`), and a ledger
column that is not `BIGINT` (`SS-LDG-005`).

### PostgreSQL column extras

`GenerationExpression` (for stored generated columns -- `Generated` may be left out, since an expression can only mean `ALWAYS`; add `"Virtual": true` for a `VIRTUAL` generated column on PostgreSQL 18+), `Generated` (`ALWAYS`, `NEVER`, or an identity: `GENERATED ALWAYS AS IDENTITY` or `GENERATED BY DEFAULT AS IDENTITY` with optional sequence options -- written in capitals, as SchemaTongs extracts it), `Collation`, `Storage` (`PLAIN`, `MAIN`, `EXTERNAL` or `EXTENDED` -- the column's TOAST strategy), `Compression` (`pglz` or `lz4`, PostgreSQL 14+), identity columns declared in `Generated` (`GENERATED BY DEFAULT AS IDENTITY` or `GENERATED ALWAYS AS IDENTITY`) beside a plain integer `DataType`. An identity's sequence options written in its `Generated` value (`GENERATED ALWAYS AS IDENTITY(START WITH 1 INCREMENT BY 5 CACHE 10)`) are applied to an existing column when they change; only the options written there are managed, so a bare `GENERATED ... AS IDENTITY` leaves the sequence as it is. A `serial`, `bigserial` or `smallserial` `DataType` is the engine's own declaration: on a new table or a new column PostgreSQL creates the sequence and makes the column its owner; on an existing serial column it is the same column and a redeploy changes nothing; on an existing plain integer column the deploy creates the sequence, makes the column its owner and sets it as the default. SchemaTongs writes a column it finds in that shape as the keyword, without a `Default`.

### MySQL column extras

`GenerationExpression` with `Generated` (`STORED` or `VIRTUAL`; omitted means `VIRTUAL`, the engine's own default), `CharacterSet`, `Collation`, and `AutoIncrement` (bool) for an `AUTO_INCREMENT` column (`Comment` is the deprecated alias of the shared `Description`) -- or spell it in `DataType` (`INT AUTO_INCREMENT`).

`DataType` accepts the engine's synonyms, and a column declared with one is not changed again on the next deploy: `INTEGER`, `BOOL`/`BOOLEAN`, `DEC`/`NUMERIC`/`FIXED`, `REAL`, `DOUBLE PRECISION`, `FLOAT4`/`FLOAT8`, `INT1`-`INT8`, `MIDDLEINT`, `LONG`/`LONG VARCHAR`/`LONG VARBINARY`, `CHARACTER`/`CHARACTER VARYING`, and the national types (`NVARCHAR`, `NCHAR`, `NATIONAL CHAR`/`VARCHAR`), which mean `utf8mb3` unless the column declares a `CharacterSet`. A bare `DECIMAL`, `CHAR`, `BIT` or `BINARY` means its default length (`DECIMAL(10,0)`, length 1). `GEOMETRYCOLLECTION` and `GEOMCOLLECTION` are the same type.

A column that sets `CharacterSet` to the table's character set and leaves `Collation` out gets the table's collation, as it would in `CREATE TABLE`. One in a different character set gets that set's default collation, which varies by engine version, so give it a `Collation` (`--Validate` reports `SS-COL-002`).

`Default` is a **literal** when it is quoted (`'n/a (unknown)'`, whatever it contains) or a number, and an **expression** when it is parenthesised (`(CONCAT('A','B'))`, `(1 + 1)`, `(UUID())`; MySQL 8.0.13+, MariaDB 10.2+). The temporal keywords (`CURRENT_TIMESTAMP`, with or without a precision) are written bare. An expression default is compared through the engine's own rendering and recorded in the expression map, so a declaration in natural form deploys once and then changes nothing; SchemaTongs writes an expression default wrapped, as the engine reports it, with MySQL's client-charset introducers removed. Two MySQL limits: `"Default": "'NULL'"` (the four-character string) reads back from `INFORMATION_SCHEMA` exactly as no default, so SchemaSmith cannot tell the two apart and does not manage that default; and MySQL below 8.0.23 refuses `(CURRENT_USER())` as a default (error 3770).

`Invisible` (bool) hides a column from `SELECT *` and from an `INSERT` that names no column list; it is still readable when named explicitly. Requires MySQL 8.0.23 or MariaDB 10.3 -- below those the column deploys visible, per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation).

`Srid` (int) restricts a spatial column to one spatial reference system -- `"Srid": 4326` deploys as `col POINT SRID 4326`, so the column accepts only geometries in that reference system. MySQL 8.0.3+ only; below that (and on MariaDB, which has no equivalent attribute at any version) the restriction is silently skipped and the column deploys unrestricted, per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). Omit `Srid` for an unrestricted spatial column.

`DataType: "JSON"` on **MariaDB** is the engine's own rendering: MariaDB has no JSON type and stores the column as `LONGTEXT` in `utf8mb4_bin`, with a column-level `json_valid` check it names after the column (10.4.3+). Declare `JSON` and nothing else -- no `CheckExpression`, `CharacterSet` or `Collation` -- and the deploy compares the live column with that rendering, so an unchanged column is not modified again, and SchemaTongs folds the rendering back to `JSON`. A **table-level** check carrying the column's name is a different thing: it is what a redeploy of a package extracted before 2.8 created, and with only that the column reads as text (`JSON_OBJECT` returns the value as an escaped string); from 11.4.13 / 13.0.2 it also blocks `MODIFY COLUMN` outright (1826). From 10.5, where the catalog records a check's level, the deploy drops such a check before it modifies the column. Below 10.4.3 there is no check to tell a JSON column from a `LONGTEXT`, so one extracts as `LONGTEXT`.

`OnUpdateCurrentTimestamp` (string) auto-refreshes a `TIMESTAMP`/`DATETIME` column on every `UPDATE` -- `"OnUpdateCurrentTimestamp": "CURRENT_TIMESTAMP"` deploys as `... ON UPDATE CURRENT_TIMESTAMP`, and an optional fractional-seconds precision round-trips exactly (`"CURRENT_TIMESTAMP(3)"`). Independent of `Default`: a column's `Default` governs its value on `INSERT`, this governs the refresh on `UPDATE` -- declare either, both, or neither. Available on every supported MySQL and MariaDB version, so no version gate applies.

### User-defined types

When a database uses user-defined types (`CREATE TYPE` / `CREATE DOMAIN`), the `DataType` value is the type name, and the type must exist before the table quench runs. How you get it there depends on the folder:

| Folder | How the type is defined |
|---|---|
| `Domain Types/` (PostgreSQL) | **Declared** — a `.json` file SchemaSmith compares and converges |
| `Enum Types/` (PostgreSQL) | **Declared** — same, with value ordering preserved |
| `Composite Types/` (PostgreSQL) | Scripted — a `.sql` file in the folder |
| `DataTypes/` (SQL Server) | Scripted — a `.sql` file in the folder |

> **Prefer the declared form where one exists.** A scripted type is a guarded `CREATE` — `CREATE TYPE … IF NOT EXISTS` or its equivalent — which runs once and then silently does nothing on every later deploy. Editing the value list or the domain's `CHECK` in the `.sql` changes nothing while the run still reports success. A declared type is compared against the database each deploy, so an edit actually converges.

### Computed/generated columns

```json
{ "Name": "FullName", "DataType": "NVARCHAR(101)", "ComputedExpression": "[FirstName] + ' ' + [LastName]", "Persisted": true }
```

(SQL Server uses `ComputedExpression`; PostgreSQL, MySQL, and MariaDB use `GenerationExpression` with the platform's syntax.)

On SQL Server a computed column's type is derived from its expression -- the DDL has no place to state one -- so
its `DataType` is descriptive: it is never applied and never compared. A change to the expression is what
changes the column.

**Nullability is optional.** Leave `Nullable` out of a computed or generated column and the
engine decides -- in practice nullable, whatever the source columns are -- and SchemaSmith never narrows it.
Declare `"Nullable": false` to ask for `NOT NULL`: SQL Server honours it on a `PERSISTED` column, PostgreSQL and
MySQL on any generated column. MariaDB cannot declare `NOT NULL` on a generated column at all, so there the engine
always decides. Ask for `NOT NULL` only where every existing row's expression is non-NULL, or the deploy fails.

---

## Memory-Optimized Tables (SQL Server)

A memory-optimized (In-Memory OLTP, "Hekaton") table lives in memory rather than on disk pages, with a
lock-free concurrency model that removes the latch and lock contention a hot table hits under load. SQL Server
asks a lot in return: the table is built differently, its indexes are declared differently, and almost nothing
about it can be altered afterwards. SchemaSmith declares the whole shape in one table file — the engine
choice, the durability, and the inline indexes — and **refuses by name** the changes SQL Server cannot make,
rather than emitting DDL that would fail halfway.

> **SQL Server only:** In-Memory OLTP has no equivalent on PostgreSQL, MySQL, or MariaDB. No parity gap —
> there is no cross-platform analogue to implement.

Set `MemoryOptimized: true` on the table, and `Durability` if you want `SCHEMA_ONLY`. Indexes are declared
exactly as they are on any other table; SchemaSmith emits them inline because that is what SQL Server requires.

```json
{
  "Schema": "[dbo]",
  "Name": "[SessionCache]",
  "MemoryOptimized": true,
  "Durability": "SCHEMA_ONLY",
  "Columns": [
    { "Name": "[SessionId]", "DataType": "BIGINT", "Nullable": false },
    { "Name": "[Payload]", "DataType": "NVARCHAR(4000)", "Nullable": true }
  ],
  "Indexes": [
    { "Name": "[PK_SessionCache]", "IndexColumns": "[SessionId]", "PrimaryKey": true, "Unique": true, "BucketCount": 1000000 }
  ]
}
```

### Prerequisites

The database needs a `MEMORY_OPTIMIZED_DATA` filegroup and the server needs In-Memory OLTP support. **SchemaSmith
creates neither, and does not degrade the table to a disk table when they are missing** — it stops before any
DDL runs, naming the table:

```
Table dbo.SessionCache is memory-optimized, but this database cannot host one: it needs In-Memory OLTP support (SERVERPROPERTY('IsXTPSupported') = 1) and a MEMORY_OPTIMIZED_DATA filegroup. SchemaSmith creates neither and does not degrade a memory-optimized table to a disk table (that would change its durability). Add the filegroup / use a supporting edition, or drop MemoryOptimized.
```

> **Why it fails instead of degrading.** Quietly deploying a disk table would change the table's durability
> and concurrency semantics while reporting success — the application would run against something that is not
> what the package asked for. Add the filegroup in a migration script, supplying the environment-specific path
> through [script tokens](script-tokens.md), or drop `MemoryOptimized`.

> **SQL Server 2014.** Only Enterprise, Developer and Evaluation editions host memory-optimized tables there, and
> their In-Memory OLTP has no foreign keys, `CHECK` or `UNIQUE` constraints and no `(max)` columns on such a table
> (2016 adds them; computed columns come in 2017). A 2014 memory-optimized table cannot be altered at all, so they
> could not be added later either. A table that declares one is refused before anything changes, naming the table
> and what it declares.

### Indexes are inline

SQL Server rejects `CREATE INDEX` against a memory-optimized table, so every index is emitted inside the
`CREATE TABLE` statement. Declare them in the ordinary `Indexes` array and SchemaSmith places them correctly —
a primary key becomes `PRIMARY KEY NONCLUSTERED`, a unique constraint a `UNIQUE NONCLUSTERED` constraint, an index
with a `BucketCount` a `HASH` index, and a `ColumnStore` index a `CLUSTERED COLUMNSTORE` index. `CompressionType` and
`XmlCompression` are ignored here; neither applies to a memory-optimized table.

### What is refused

Because SQL Server has no `ALTER` for any of it, SchemaSmith reports these by name and stops rather than
attempting them. Each is a table recreate — do it in a migration script.

| Change | Why it cannot be applied |
|---|---|
| `MemoryOptimized` on or off | No `ALTER` converts a table to or from the In-Memory engine. |
| `Durability` | No `ALTER` for a memory-optimized table's durability. |
| Adding, removing, or altering an inline index | Memory-optimized indexes are immutable through ordinary `CREATE`/`DROP INDEX` — including a uniqueness change or a change of key columns. |
| `BucketCount` | Same immutability. Comparison allows for SQL Server rounding the count up to the next power of two, so only a genuine change is reported. |

### Ownership

Every other SQL Server table carries its SchemaSmith ownership in a `ProductName` extended property.
**Memory-optimized tables reject extended properties outright**, so ownership for them is recorded in a
`SchemaSmith.ProductOwnership` table in the target database instead. This is a storage change, not a
behaviour change: drop-by-absence, cross-product protection and `PreventDrop` all work exactly as they do
elsewhere, because the ownership rows are folded into the same comparison the extended-property scan feeds.
Rows for tables that no longer exist are pruned on each deploy.

### Placement cannot be combined

A memory-optimized table lives in the `MEMORY_OPTIMIZED_DATA` filegroup, so it cannot also declare
`FileGroup`, `TextImageFileGroup`, `FileStreamFileGroup`, or `PartitionScheme`. [`--Validate`](validate.md)
reports that combination as `SS-XTP-001` before you deploy.

## Always Encrypted (SQL Server)

Always Encrypted lets SQL Server store sensitive column data in encrypted form that the server itself cannot read — only authorized clients holding the Column Master Key can decrypt. SchemaTongs extracts encrypted columns and captures all three encryption properties; SchemaQuench declares them with the exact `ENCRYPTED WITH (…)` syntax SQL Server requires. Extract once, deploy everywhere the CMK is distributed — no hand-written DDL.

> **SQL Server only:** Always Encrypted is a SQL Server feature with no equivalent on PostgreSQL, MySQL, or MariaDB. No parity gap — there is no cross-platform AE analogue to implement. A package for another engine that carries `EncryptionType`, `EncryptionKey` or `EncryptionAlgorithm` on a column fails to load, naming the property and the file: every package property must belong to its engine.

### Column properties

These three properties appear on SQL Server column definitions only and are ignored on all other platforms.

| Property | Type | Default | Description |
|---|---|---|---|
| `EncryptionType` | string | `"NONE"` | Encryption type: `"DETERMINISTIC"` (repeatable ciphertext, supports equality comparisons) or `"RANDOMIZED"` (non-repeatable ciphertext, stronger protection). `"NONE"` or absent means no encryption. |
| `EncryptionKey` | string | `""` | Column Encryption Key name, bracket-wrapped (e.g., `"[MyCEK]"`). The key must exist in the target database before the table is created. SchemaTongs extracts every column master key and column encryption key to `Prerequisites/AlwaysEncryptedKeys.sql`, which creates them on a database that lacks them. |
| `EncryptionAlgorithm` | string | `""` | Encryption algorithm name. The only currently supported value is `"AEAD_AES_256_CBC_HMAC_SHA_256"`. |

When `EncryptionType` is not `"NONE"`, SchemaQuench emits `ENCRYPTED WITH (COLUMN_ENCRYPTION_KEY = [EncryptionKey], ENCRYPTION_TYPE = [EncryptionType], ALGORITHM = '[EncryptionAlgorithm]')` in the column DDL.

### Example

```json
{
  "Name": "[Customer]",
  "Schema": "[dbo]",
  "Columns": [
    { "Name": "[CustomerId]",  "DataType": "INT",          "Nullable": false },
    { "Name": "[SSN]",         "DataType": "NVARCHAR(11)", "Nullable": false,
      "Collation": "Latin1_General_BIN2",
      "EncryptionType": "DETERMINISTIC",
      "EncryptionKey": "[CustomerCEK]",
      "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" },
    { "Name": "[Notes]",       "DataType": "NVARCHAR(500)", "Nullable": true,
      "EncryptionType": "RANDOMIZED",
      "EncryptionKey": "[CustomerCEK]",
      "EncryptionAlgorithm": "AEAD_AES_256_CBC_HMAC_SHA_256" }
  ]
}
```

> **Note:** Encrypted columns require a BIN2 collation (e.g., `Latin1_General_BIN2`) on character types. SQL Server enforces this — a non-binary collation on an encrypted column fails at DDL execution time.

### Works and limitations

**Declaring encrypted columns and extracting them both work.** Add new encrypted columns to a table JSON; SchemaQuench creates them with the declared CEK, type, and algorithm, and a redeploy leaves an unchanged column alone. SchemaTongs extracts existing encrypted columns and maps `EncryptionType`, `EncryptionKey`, and `EncryptionAlgorithm` correctly, and writes the keys they use to the [Prerequisites folder](#sql-server-default-folders), so an extracted package deploys to an empty database.

**Key secrets stay out.** The extracted column master key records only where the key lives (`KEY_PATH`, a certificate store or a key vault). The column encryption key is stored encrypted by that master key. A client that reads or writes the encrypted columns needs access to the same certificate or vault key on every environment.

**Changing the encryption settings on a populated column is not supported in-quench.** If you change `EncryptionType`, `EncryptionKey`, or `EncryptionAlgorithm` on a column that already has data — or add `EncryptionType` to a column that was previously plaintext, or remove it from an encrypted one — SchemaQuench raises a hard error before any DDL runs, names the column, and points you at the workaround. The column is left untouched.

This is a fundamental SQL Server constraint, not a tooling limitation. A standard (non-enclave) SQL Server holds no Column Master Key and cannot decrypt or re-encrypt data server-side; re-encryption requires client-side key access that SchemaQuench does not have. The guard fires in both live and WhatIf mode so the constraint is visible in previews before any deployment runs.

**Workaround — Before/After full-table rebuild:**

1. **Before script:** create the new table with the target encrypted schema; `INSERT INTO new SELECT * FROM old` over a `Column Encryption Setting=Enabled` connection (the ADO.NET driver handles decrypt/re-encrypt client-side); drop foreign keys and constraints on the old table; drop the old table; `sp_rename` the new table.
2. **After script:** recreate foreign keys, constraints, and extended properties.

This is the same approach SQL Server Management Studio uses for Always Encrypted changes. Run it in a maintenance window — referential integrity is briefly broken between the Before and After steps.

---

## Indexes

Every entry in the `Indexes` array defines an index or key constraint on the table. The shared shape covers the common cases; per-platform index types extend it.

### Index kinds by engine

Where each kind of index is declared. Most are entries in `Indexes`; a kind keyed by something other than a column list has a list of its own.

| Kind | SQL Server | PostgreSQL | MySQL | MariaDB |
|---|---|---|---|---|
| Ordinary index or key | `Indexes` | `Indexes` | `Indexes` | `Indexes` |
| Columnstore | `Indexes`, `ColumnStore` | — | — | — |
| Hash | `Indexes`, `BucketCount` (memory-optimized tables) | `Indexes`, `AccessMethod: hash` | `Indexes`, `IndexType: HASH` (MEMORY tables) | `Indexes`, `IndexType: HASH` (MEMORY tables) |
| GIN, GiST, BRIN, SP-GiST | — | `Indexes`, `AccessMethod` | — | — |
| Full-text | [`FullTextIndex`](#full-text-index-sql-server) | `Indexes`, `AccessMethod: gin` over a `tsvector` | [`FullTextIndexes`](#full-text-indexes-mysql) | [`FullTextIndexes`](#full-text-indexes-mysql) |
| Spatial | [`SpatialIndexes`](#spatial-indexes-sql-server) | `Indexes`, `AccessMethod: gist` (PostGIS) | `Indexes`, `IndexType: SPATIAL` | `Indexes`, `IndexType: SPATIAL` |
| XML | [`XmlIndexes`](#xml-indexes-sql-server), selective ones included | — | — | — |
| JSON | [`JsonIndexes`](#json-indexes-sql-server) (2025) | `Indexes`, `AccessMethod: gin` over `jsonb` | `Indexes`, a functional key part (8.0.13+) | an index on a generated column |
| Vector | not declarable ([below](#sql-server-index-extras)) | `Indexes`, `AccessMethod: hnsw` or `ivfflat` (pgvector) | none in the Community server | `Indexes`, `IndexType: VECTOR` (11.7+) |
| Exclusion | — | [`ExcludeConstraints`](#exclude-constraints-postgresql) | — | — |

### Shared index properties

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Index or constraint name. |
| `PrimaryKey` | bool | `false` | `true` for a primary key constraint. |
| `Unique` | bool | `false` | `true` for a unique index. |
| `UniqueConstraint` | bool | `false` | `true` for a UNIQUE constraint (as opposed to a unique index). |
| `IndexColumns` | string | | Comma-separated column names with optional sort direction. |
| `Description` | string | | The index's description: `MS_Description` on the index or its key constraint on SQL Server, `COMMENT ON INDEX` on PostgreSQL, the index `COMMENT` on MySQL and MariaDB. See [Descriptions](#descriptions). |
| `ShouldApplyExpression` | string | | Conditional inclusion. See [Conditional Application](#conditional-application). |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata. See [Custom Properties](custom-properties.md). |

### SQL Server index extras

On a graph table, an index can name the engine's pseudo-columns as key parts: `$node_id` on a node table, `$edge_id`, `$from_id` and `$to_id` on an edge table (`"IndexColumns": "$from_id,$to_id"`, bare, as `CREATE INDEX` takes them). SchemaTongs writes such an index under those names; the GUID-suffixed columns SQL Server stores it over never reach the package, and the engine's own `GRAPH_UNIQUE_INDEX` is neither extracted nor dropped as an unknown index.

`CompressionType` (NONE/ROW/PAGE, or MIXED to keep the live compression; unset on a columnstore index means COLUMNSTORE), `Clustered`, `ColumnStore`, `FillFactor`, `UpdateFillFactor`,
`FileGroup`, `PartitionScheme`, `PartitionColumn`, `IgnoreDuplicateKey`, `PadIndex`, `BucketCount`, `Disabled`.

| Property | Type | Default | Notes |
|---|---|---|---|
| `IncludeColumns` | string | | Comma-separated `INCLUDE` columns of a nonclustered index -- the covering columns carried in the leaf level without being part of the key. |
| `FilterExpression` | string | | The `WHERE` clause of a filtered index, without the keyword. Compared through [expression change detection](schemaquench.md#expression-change-detection), so SQL Server's own rewrite of it does not read as a change. |
| `ColumnStore` | bool | `false` | A columnstore index. With `Clustered` it is the table's clustered columnstore index and takes no columns. Without it, it is a nonclustered columnstore index over the columns you list, in either `IndexColumns` or `IncludeColumns` (SchemaTongs writes `IncludeColumns`, because SQL Server stores them as included columns). The order you list them in does not matter; for a sort order, use `Order`. |
| `BucketCount` | int | `null` | Only for an index on a [memory-optimized table](#memory-optimized-tables-sql-server). Setting it makes the index a **hash** index (`HASH … WITH (BUCKET_COUNT = n)`); leaving it unset makes it a range index. Size it at roughly one to two times the number of distinct key values — too few buckets lengthens the collision chains, too many wastes memory. SQL Server rounds the count **up to the next power of two**, so a declared `1000` deploys as `1024` and SchemaSmith compares the two as equal rather than churning. **Changing it on a deployed table is refused**, along with any other inline-index change. |

`FileGroup` follows the same name-only, unset-means-unmanaged contract as the table property above. Worth knowing when declaring one on a table but not its indexes: an index created with no filegroup of its own follows **its table**, not the database default. An index is declared independently of its table's filegroup, which is what lets you keep a large table's data and its indexes on separate storage.

`PartitionScheme` and `PartitionColumn` work the same way, and are read independently of the table's own placement — an index is **not** required to be aligned with its table. A nonclustered index on a partitioned table may sit on a single filegroup, and an index on an ordinary heap may itself be partitioned; both are real designs, so neither is inferred from the other. As on the table, a declared scheme that differs from where the index already lives is refused rather than rebuilt.

| Property | Type | Default | Description |
|---|---|---|---|
| `IgnoreDuplicateKey` | bool | `false` | `IGNORE_DUP_KEY`. **This changes what your application sees, not how fast it runs.** With it off (the default), inserting a duplicate into a unique index fails the whole statement with error 2601 and nothing is written. With it on, the duplicate row is discarded with a warning and **the rest of the statement succeeds** — so a multi-row `INSERT` containing one duplicate lands the other rows instead of rolling back. Only valid on a unique index or unique constraint. |
| `PadIndex` | bool | `false` | `PAD_INDEX` — applies `FillFactor` to the intermediate index pages as well as the leaf pages. Has no effect without a `FillFactor`, which is why it is declared alongside it rather than on its own. |
| `Disabled` | bool | `false` | The index is disabled (`ALTER INDEX … DISABLE`): its definition stays in the catalog, but it holds no data and enforces nothing. This is declared state, converged once the index exists. Declared `true`, a live index is disabled after it is created. Left at the default, an index someone disabled by hand is **rebuilt**, which is what enables it — so a unique index the package says exists enforces again, and the rebuild reports the truth if the rows no longer satisfy it. A disabled index whose definition changed is replaced like any other. Two engine facts worth knowing before declaring it: disabling a **clustered** index makes the table unreadable until it is rebuilt, and disabling a primary key's or unique constraint's index disables every foreign key that references it. SchemaTongs extracts a disabled index with `Disabled: true`. |
| `Order` | string | `null` | `ColumnStore` only: the `ORDER (…)` columns of an ordered columnstore index, comma-separated in sort order (`"[OrderDate],[CustomerId]"`). A clustered columnstore index from SQL Server 2022, a nonclustered one from 2025; below that the index is created unordered and a downgrade recorded. A changed order re-creates the index. |

**A change to `PadIndex`, or to `IgnoreDuplicateKey` on an index that is not a constraint's, rebuilds the index in place** (`ALTER INDEX … REBUILD WITH (…)`) rather than dropping it and creating it again. The end state is the same, the index keeps serving queries throughout, and a clustered index's nonclustered indexes are not rebuilt twice. The rebuild keeps the index's compression and fill factor. SQL Server cannot change a primary key's or unique constraint's `IGNORE_DUP_KEY` in place, so that change still drops and re-creates the constraint.

**Index kinds a package cannot declare yet:** vector indexes (SQL Server 2025). On current 2025 builds `CREATE VECTOR INDEX` needs the `PREVIEW_FEATURES` database scoped configuration, and a table with a vector index refuses every `INSERT`, `UPDATE` and `DELETE`, so a declared one would make its table read-only to data delivery. SchemaTongs leaves them out of the table file and names each one in a warning, and SchemaQuench leaves them alone on deploy -- it neither compares them nor drops them, even with [`DropUnknownIndexes`](configuration.md#dropunknownindexes) on. Create and maintain them with a script in the template's `After` slot. Selective XML indexes are declared in [`XmlIndexes`](#selective-xml-indexes), and JSON indexes in [`JsonIndexes`](#json-indexes-sql-server).

**On indexed views:** SQL Server rejects `IGNORE_DUP_KEY` on a view index outright ("Cannot define an index on a view with ignore_dup_key index option"), so there is nothing to declare there. `PadIndex` **is** supported on an index inside an `Indexed Views/` definition.

### PostgreSQL index extras

`AccessMethod` (e.g., `btree`, `gin`, `gist`), `IncludeColumns` (PostgreSQL 11+ covering indexes), `Tablespace`, and `StorageParameters`.

**Operator classes and collations go in the key.** PostgreSQL writes them positionally inside the key list, so `IndexColumns` carries them the same way: `"name gin_trgm_ops"`, `"name COLLATE \"C\" DESC"`, `"lower(name) COLLATE \"C\" text_pattern_ops"`, and operator-class parameters on 13+ as `"body gist_trgm_ops (siglen=32)"`. SchemaSmith compares keys in the engine's own form. An operator class that is the access method's default for the column's type, or a `COLLATE` naming the column's own collation, is the same index as one written without it, so spelling it out does not churn. A changed operator class, collation or parameter replaces the index. SchemaTongs writes only what differs from the defaults. The same key syntax works on materialized-view indexes and in an exclusion constraint's `Column`.

| Property | Type | Default | Description |
|---|---|---|---|
| `IncludeColumns` | string | | Comma-separated `INCLUDE` columns (PostgreSQL 11+): non-key columns stored in the index so a query over them can be answered from the index alone. |
| `FilterExpression` | string | | The `WHERE` clause of a partial index, without the keyword. Compared through [expression change detection](schemaquench.md#expression-change-detection), so PostgreSQL's own rendering of it does not read as a change. |
| `NullsNotDistinct` | bool | `false` | On a unique index or unique constraint, treats NULLs as equal, so only one row may hold NULL in the key (`NULLS NOT DISTINCT`). PostgreSQL 15+; below that the clause is dropped per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). |
| `WithoutOverlaps` | bool | `false` | On a primary key or unique constraint whose last column is a range or multirange: rows with the same values in the other columns may not have overlapping ranges (`WITHOUT OVERLAPS`, a temporal key). The backing index is GiST, which the flag implies -- no `AccessMethod` is needed, and extraction writes none -- and a scalar key column needs the `btree_gist` extension. PostgreSQL 18+; below that the key is created without the clause per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). |
| `Deferrable` | bool | `false` | `DEFERRABLE` on a primary key or unique constraint. A plain index cannot be deferred, so it applies only to the constraint forms. |
| `InitiallyDeferred` | bool | `false` | `INITIALLY DEFERRED` on a deferrable primary key or unique constraint: the check waits for commit unless a transaction asks otherwise. |
| `Clustered` | bool | `false` | Marks the index as the table's cluster index (`ALTER TABLE … CLUSTER ON`), which PostgreSQL's `CLUSTER` command then uses. It does not reorder rows itself. Clearing it runs `SET WITHOUT CLUSTER`. |
| `FillFactor` | int | unset | `fillfactor`, written into the `CREATE` only when declared and converged in place with `ALTER INDEX … SET` when it changes. Unset means the engine's own default for the index's access method — 90 for btree and GiST, 75 for hash, 80 for SP-GiST — which is what an index created without the option already has, so nothing is written and a redeploy is a no-op. Access methods with no fill factor (GIN, BRIN, extension methods such as `hnsw`) never get the option. SchemaTongs writes `FillFactor` only when the index carries the option. |

**An invalid index is replaced.** A `CREATE INDEX CONCURRENTLY` that fails leaves its index behind marked invalid: present by name, used by no query. The deploy does not take it for the declared index — it names it in a warning, drops it, and creates the declared index.

**`NullsNotDistinct` on a primary key does nothing.** A primary key's columns cannot be NULL, so the clause has nothing to decide and PostgreSQL never records it on one. The deploy leaves it off the key rather than re-creating the key on every run, and `--Validate` reports the declaration (`SS-IDX-004`). Declare it on a unique index or unique constraint, where it decides whether two NULL keys collide.

`StorageParameters` is an open `{ "key": "value" }` map carrying the index's `WITH (...)` storage options, so
each access method's own options are expressible without SchemaSmith maintaining a list of them — PostgreSQL
validates each key against the access method at create time and reports a bad one itself. Leave it unset and
storage options are unmanaged.

```json
{ "Name": "[IX_Doc_Tags]", "IndexColumns": "[Tags]", "AccessMethod": "gin", "StorageParameters": { "fastupdate": "off" } }
```

> **Not the place for `fillfactor`.** It has its own `FillFactor` property, which converges in place through
> `ALTER INDEX … SET`. SchemaSmith keeps it out of this map so the two cannot disagree.

**A change here rebuilds the index rather than altering it.** Some options genuinely cannot be altered in
place — `hnsw`'s `m` and `ivfflat`'s `lists` among them — so rather than converging the ones that can and
silently ignoring the ones that cannot, any difference in the set drops and recreates the index. The
comparison is order-insensitive, because PostgreSQL returns `reloptions` in its own order.

`Tablespace` places the index. An index does **not** follow its table's tablespace — created with no clause it lands wherever `default_tablespace` points, which is usually but not always the same place. Omitting it means placement is **not managed**, which is not the same as declaring the database default: an index a DBA placed by hand is left exactly where it is. Create-time only — moving an existing index rebuilds it, so a declared tablespace that differs from where the index already lives is refused by name rather than performed. An index on a partitioned table is set instead, for the same reason as the table: it only says where new partitions' indexes go.

### MySQL index extras

`IndexType` (`BTREE`, `HASH`, `FULLTEXT`, `SPATIAL`; `VECTOR` on MariaDB), `Visible`/`Invisible` flag where supported. MySQL and MariaDB indexes take no `IncludeColumns` or `FilterExpression`: neither engine has covering or partial indexes.

**Primary keys on an existing table.** A table that already exists takes the primary key its package declares: one is added where the table has none, and a key over different columns is replaced in a single `ALTER TABLE`, rows intact. An `AUTO_INCREMENT` column that no longer leads the key gets an index of its own unless another index already leads with it. A key a foreign key needs, on either side of the relationship, is kept as it is and the deploy says so; change the foreign key first. A primary key the package does not declare is never dropped. Full and [`IndexOnlyTableQuenches`](#template-settings-intent) deploys behave the same, and `--WhatIf` reports the change without making it.

**MariaDB: temporal keys.** `WithoutOverlaps: true` on a primary key or unique key whose last `IndexColumns` part names one of the table's [`Periods`](configuration.md#application-time-periods) deploys `UNIQUE KEY (col, period WITHOUT OVERLAPS)`: rows with the same values in the other parts may not have overlapping periods (MariaDB 10.5.3+). The catalog lists such a key over the period's end and start columns, and the deploy compares a declared key the same way, so a redeploy leaves it alone on every version. Extraction names the period last and writes the flag from 11.4, where the catalog can say which period a key is over; below that -- the same blind spot the periods themselves have -- it reads back as a plain unique key over those two columns. Below 10.5.3 the key is created over the period's columns without the clause, per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). `--Validate` stops a `WithoutOverlaps` on a key that is not unique (`SS-IDX-002`) or whose last part is not a declared period (`SS-IDX-003`).

**MariaDB: vector indexes.** `IndexType: "VECTOR"` over one `NOT NULL` `VECTOR(n)` column deploys `CREATE VECTOR INDEX` (MariaDB 11.7+), for nearest-neighbour searches with `VEC_DISTANCE`. `M` (3 to 200) and `Distance` (`euclidean` or `cosine`) set the index's options; left out, the server's `mhnsw_default_m` and `mhnsw_default_distance` apply. A table takes one vector index. MariaDB has no `ALTER` for either option, so when a deployed index declares a different `M` or `Distance` than it was built with, the deploy drops it and creates it again with the new ones (`Rebuilding VECTOR index ...` in the log; WhatIf reports it and changes nothing). An option left out compares as the server's current default. Rebuilding a vector index over a large table takes as long as building it did. SchemaTongs reads them from `SHOW CREATE TABLE`, so an extracted index carries the options it was declared with. MySQL's Community server has no vector index at any version, and MariaDB below 11.7 has none: there a declared one is skipped and a downgrade is recorded, per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). `--Validate` reports a vector index that is not over one `NOT NULL` vector column (`SS-IDX-005`) and a second one on a table (`SS-IDX-006`).

### Examples

```jsonc
// Primary key (SQL Server)
{ "Name": "[PK_Product_ProductID]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[ProductID]" }

// Filtered unique index (PostgreSQL)
{ "Name": "ux_customer_email_active", "Unique": true, "IndexColumns": "email", "FilterExpression": "is_active = true" }

// Covering index (SQL Server)
{ "Name": "[IX_Customer_Name]", "IndexColumns": "[LastName] ASC, [FirstName] ASC", "IncludeColumns": "[Email], [Phone]" }
```

---

## Foreign Keys

Referential integrity lives in the table JSON alongside columns and indexes, not in separate migration scripts. The `ForeignKeys` array captures each relationship: the local columns, the related table they reference, and the optional cascade actions for deletes and updates. SchemaQuench reads the array, diffs it against the live database, and adds, drops, or recreates constraints to match.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Constraint name. |
| `Columns` | string | | Comma-separated local column names. |
| `RelatedTableSchema` | string | platform default | Schema of the referenced table (`dbo` on SQL Server, `public` on PostgreSQL, omitted on MySQL). |
| `RelatedTable` | string | | Referenced table name. |
| `RelatedColumns` | string | | Comma-separated referenced column names. |
| `DeleteAction` | string | `null` | `"NO ACTION"`, `"CASCADE"`, `"SET NULL"`, `"SET DEFAULT"`, or `"RESTRICT"` where supported. |
| `UpdateAction` | string | `null` | Same values as `DeleteAction`. |
| `Deferrable` | bool | `false` | **PostgreSQL only.** `DEFERRABLE`: the key may be checked at commit instead of per statement. A change drops and re-creates the key. |
| `InitiallyDeferred` | bool | `false` | **PostgreSQL only.** `INITIALLY DEFERRED` on a deferrable key: the check waits for commit unless a transaction asks otherwise. A change drops and re-creates the key. |
| `Enforced` | bool | omitted = not managed | **SQL Server and PostgreSQL.** `false` keeps the key defined but not checked: `NOCHECK CONSTRAINT` on SQL Server; `NOT ENFORCED` on PostgreSQL 18, and below 18 the key deploys enforced and the deployment summary records a downgrade (`UnsupportedFeaturePolicy`). Converges in place. Omitted, a new constraint is created with the default and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `Validated` | bool | omitted = not managed | **SQL Server and PostgreSQL.** `false` creates the constraint without checking the rows already in the table (`WITH NOCHECK` on SQL Server, `NOT VALID` on PostgreSQL), which leaves it untrusted. `true` over such a constraint re-checks those rows (`WITH CHECK CHECK CONSTRAINT` / `VALIDATE CONSTRAINT`), and the deploy fails if any violate it -- the engine reporting the truth. A validated constraint cannot be un-validated, so `false` over one changes nothing. Omitted, a new constraint is created validated and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `NotForReplication` | bool | omitted = not managed | **SQL Server only.** `NOT FOR REPLICATION`: the constraint is not checked when a replication agent applies changes. Create-time state, so a declared change drops and re-creates the constraint. Omitted, a new constraint is created without it and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `MatchType` | string | `"SIMPLE"` | **PostgreSQL only.** `"SIMPLE"`, `"FULL"` or `"PARTIAL"` -- how a multi-column key with some NULL columns is matched. The default is PostgreSQL's own `SIMPLE` (a row with any NULL key column is not checked), so an omitted key deploys what `CREATE TABLE` gives; with `FULL`, a row whose key is only partly NULL is rejected rather than escaping the check. |
| `SetNullColumns` | string | | **PostgreSQL 15+.** With `DeleteAction: "SET NULL"` or `"SET DEFAULT"`, the comma-separated subset of `Columns` set when the referenced row is deleted (`ON DELETE SET NULL (col, ...)`, `ON DELETE SET DEFAULT (col, ...)`); the other key columns keep their values. Omitted means every column. Below 15 the key is created with the plain action per the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). `--Validate` stops it with any other action or naming a column outside the key (`SS-FK-007`). |
| `ShouldApplyExpression` | string | | Conditional inclusion. |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Description` | string | `null` | **PostgreSQL only.** `COMMENT ON CONSTRAINT`. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | `null` | Custom metadata. |

For composite foreign keys, list all columns in both `Columns` and `RelatedColumns` in matching order.

### FKs in schema templates

In a schema template, `RelatedTableSchema` is optional when the referenced table lives in the same iteration schema. If you omit it, SchemaQuench resolves it to `{{SchemaName}}` at runtime -- so `FK_Orders_Customer` with no `RelatedTableSchema` wires up correctly to `acme.Customers` during the `acme` iteration without any extra configuration.

For foreign keys that cross schema boundaries -- for example, a tenant's `Orders` table referencing `dbo.Countries` on SQL Server or `public.countries` on PostgreSQL -- set `RelatedTableSchema` explicitly to the target schema name. That explicit literal is preserved as-is through every iteration.

```jsonc
{
  "Name": "FK_Orders_Country",
  "Columns": "CountryCode",
  "RelatedTable": "Countries",
  "RelatedTableSchema": "[dbo]",
  "RelatedColumns": "Code"
}
```

For a complete cross-schema FK example with both same-iteration and cross-schema references in one table, see the [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md#cross-schema-references) chapter.

---

## DataDelivery

Lookup tables, configuration rows, the reference data every environment needs to run -- that data is a schema-management problem as much as the tables themselves. The `DataDelivery` block declares how those rows land in the target database, alongside the table definition, so reference data travels with the schema it depends on.

Declare how a table's data gets merged into the target database and let SchemaQuench handle the rest. Add a `DataDelivery` block to the table JSON, point it at a `.tabledata` file, tell it what a "match" looks like, and SchemaQuench delivers the data in foreign-key order -- no hand-rolled merge scripts.

Tables without a `DataDelivery` block are left alone. Tables that declare one are picked up automatically during the data delivery step -- see [SchemaQuench -- Table Data Delivery](schemaquench.md#table-data-delivery) for the runtime behavior.

### Properties

| Property | Type | Default | Description |
|---|---|---|---|
| `ContentFile` | string | | Path to the row data, relative to the template root. Typically produced by DataTongs as a `.tabledata` file (raw JSON array). |
| `ContentEncoding` | string | `Json` | Encoding of `ContentFile`: `Json` (default) or `Xml`. Accepted on every platform. See [Content Encoding](#content-encoding) below. |
| `Columns` | string | | Optional. The comma-separated columns the `ContentFile` was extracted with; a name that holds a comma is written in the platform's delimiters (`[Last, First]`). A listed column is delivered even when no row carries it, written NULL, so a column that was NULL in every extracted row still updates the target. DataTongs writes it on SQL Server, whose extraction leaves such a column out. Omitted, the delivered columns are the ones present in the data. |
| `MergeType` | string | | One of `Insert`, `Insert/Update`, `Insert/Update/Delete`. Required to deliver: a delivery without it, or with `None`, is not run. See [MergeType](#mergetype) below. |
| `MatchColumns` | string | | Comma-separated column names that identify a row. Prefix a column with `*` for NULL-safe comparison on nullable keys. Matches the `KeyColumns` concept in DataTongs. |
| `MergeFilter` | string | `""` | Optional SQL `WHERE` clause (without the `WHERE` keyword). Scopes both the rows considered for matching and, when delete is enabled, the rows eligible for deletion. |
| `MergeDisableTriggers` | bool | `false` | **SQL Server, PostgreSQL.** Wrap the merge in `ALTER TABLE ... DISABLE TRIGGER ALL` / `ENABLE TRIGGER ALL`. On PostgreSQL that needs superuser when the table has foreign-key or deferrable-constraint triggers. MySQL and MariaDB cannot disable a trigger, so there it has no effect. |
| `MergeDisableRules` | bool | `false` | **PostgreSQL.** Disable rewrite rules on the table during the merge. |
| `MergeUpdateDescendents` | bool | `false` | **PostgreSQL.** When `true`, the merge targets descendant partitions as well as the specified table. When `false` (the default), the merge uses `ONLY` so descendant tables are left untouched. |
| `TimeZone` | string | | **MySQL, MariaDB.** The session time zone, as an offset such as `+00:00`, that the `ContentFile`'s `TIMESTAMP` values were extracted in. Delivery runs in the same zone, so the values arrive unchanged wherever the target server's zone is. DataTongs sets it to `+00:00`. Without it, delivery reads the values in the target session's zone, which is right for data written in that zone. |
| `ShouldApplyExpression` | string | `""` | Optional SQL predicate evaluated against the target at deploy time. Exactly three tokens are resolved in it before it runs: `{{SchemaName}}` (schema templates) and the per-target [`{{ServerMajorVersion}}` and `{{CompatibilityLevel}}`](script-tokens.md#servermajorversion-and-compatibilitylevel), the same vocabulary a folder gate speaks. Package `ScriptTokens` and `Extensions`-derived tokens are **not** resolved here, so write anything else in terms of what the target can answer directly (`DB_NAME()`, `current_database()`, a catalog lookup). Blank or absent always applies. When `DataDelivery` is an array of two or more deliveries, every entry must set one. See [Multiple Deliveries](#multiple-deliveries) below. |
| `VariantName` | string | `""` | Optional label naming the intent behind a delivery's `ShouldApplyExpression`. Appears in the deployment log when that delivery is skipped or when its gate errors. Max 128 characters. |

A row value that is a JSON object or array, delivered into a text column, arrives as its compact JSON text (`{"a":1,"b":[1,2.50]}`, numbers exactly as written), on every engine and every SQL Server compatibility level; a JSON column receives it as a document. A string value arrives as the string.

### MergeType

| Value | Behavior |
|---|---|
| `Insert` | Missing rows inserted. Existing rows and extra rows left alone. The seed-data pattern. |
| `Insert/Update` | Missing rows inserted, changed rows updated. Extra rows left alone. Good for reference tables where environments can append local rows. The demo products use this. |
| `Insert/Update/Delete` | Full sync. Missing rows inserted, changed rows updated, and target rows that don't exist in the source data are deleted. When `MergeFilter` is set, deletes are scoped by the filter so rows outside it are never removed. |

The chosen idiom is platform-specific -- `MERGE` on SQL Server and on PostgreSQL 15 and later (an `UPDATE` plus an `INSERT ... WHERE NOT EXISTS` on an older PostgreSQL target), `INSERT ... ON DUPLICATE KEY UPDATE` with a separate delete step on MySQL and MariaDB -- but the declarative contract is the same on every platform.

### Content Encoding

`ContentEncoding` selects how SchemaQuench shreds the `ContentFile`, and every platform accepts `Xml` -- but the reason to reach for it, and how it's actually applied, differs by engine.

On **SQL Server**, the default `Json` encoding shreds the content with `OPENJSON`, which requires compatibility level 130 (SQL Server 2016+). If your target database is left at an older compatibility level (100--120, common where a line-of-business app is certified against an older level), SchemaQuench converts a `Json` delivery to the XML shape as it reads the content file and shreds it with the XML data-type methods (`.nodes()` / `.value()`), a path that works at every compatibility level. The same package's data deploys on a legacy target unchanged. Setting `"ContentEncoding": "Xml"` ships the content already in that shape, so nothing is converted at deploy time.

On **PostgreSQL**, `Xml` is shredded natively with `xmltable()` at every supported version -- there's no compatibility cliff to route around there, so it's a stylistic choice rather than a necessity.

On **MySQL and MariaDB**, neither engine can shred XML dynamically (both reject a non-constant XPath outright), so SchemaSmith converts an `Xml`-encoded payload to JSON once, up front, and shreds the result exactly as it would a hand-authored JSON payload. Declaring `Xml` there keeps your content files in the same shape as the packages you keep for other engines -- not a version-reach benefit, since MySQL/MariaDB never had a compatibility-level cliff to begin with.

You choose the encoding per delivery, and SchemaSmith shreds whichever you declared, with the conversions above: a `Json` delivery aimed at a SQL Server database below compatibility level 130 is delivered as XML, and an `Xml` delivery on MySQL or MariaDB is converted to JSON before it is shredded. Nothing is skipped.

The XML row shape is a documented, stable contract -- one `<c>` element per column, named by an `n` attribute so any column name (including `[Order Date]`) is carried verbatim:

```xml
<rows>
  <row><c n="code">A001</c><c n="name">Widget</c><c n="price">7.25</c></row>
  <row><c n="code">B002</c><c n="name">Gadget</c></row>
</rows>
```

- An **absent `<c>`** is `NULL` (row `B002` above has no `price`).
- **Binary** columns are base64; **geometry/geography** is WKT with a companion `<c n="Column.STSrid">` carrying the SRID, which every engine's extraction produces; **dates** are ISO-8601.

You don't have to hand-author this shape: `DataTongs --DeliveryEncoding=Xml` extracts a table's data directly in it and stamps `"ContentEncoding": "Xml"` on the delivery for you, on every source engine (see [DataTongs](datatongs.md#delivery-encoding-xml-for-legacy-sql-server)) -- SQL Server extracts XML natively, and PostgreSQL/MySQL/MariaDB convert their normal JSON extraction into the identical shape.

### Multiple Deliveries

A table's `DataDelivery` is either a single object (the form above, unchanged) or an **array of independently-gated deliveries**. Each array entry is a full `DataDelivery` object -- its own `ContentFile`, `MergeType`, `MergeFilter`, and the rest. This is the mechanism behind three common patterns:

- **Environment-gated seed/test data.** Ship fixture or test rows that only land in dev or test databases.
- **Per-environment variants.** A rich dataset for dev, a minimal reference set for production -- same table, mutually exclusive gates.
- **Additive patch slices.** Several deliveries with disjoint `MergeFilter`s, each covering its own slice of the table, all applying together.

Unlike the single-match variant pattern used elsewhere in the schema package (see [Full-Text Index](#full-text-index-sql-server)), data deliveries are **not** "one match wins": at quench time, **every** delivery whose `ShouldApplyExpression` passes applies, in declared order. That's what makes additive patch slices possible -- and it's why an array of two or more deliveries requires a `ShouldApplyExpression` on every entry (an ungated entry alongside others would always apply, defeating the point of gating); loading an array that omits one on any entry fails with a clear error before any deployment work begins.

**Pattern 1 -- environment-gated seed data (SQL Server, bare-object form):**

```jsonc
// inside the table file
"DataDelivery": {
  "ContentFile": "data/dbo.TestFixtures.tabledata",
  "MergeType": "Insert/Update/Delete",
  "MatchColumns": "[FixtureId]",
  "ShouldApplyExpression": "DB_NAME() LIKE '%_dev' OR DB_NAME() LIKE '%_test'",
  "VariantName": "Dev/test fixtures"
}
```

A single delivery can carry a `ShouldApplyExpression` on its own -- no array required. This table's fixture rows only merge into databases whose name ends `_dev` or `_test`; everywhere else, delivery is skipped for this table.

**Pattern 2 -- per-environment variants (PostgreSQL, mutually exclusive gates):**

```jsonc
// inside the table file
"DataDelivery": [
  {
    "ContentFile": "data/public.product_catalog.dev.tabledata",
    "MergeType": "Insert/Update/Delete",
    "MatchColumns": "product_id",
    "ShouldApplyExpression": "current_database() = 'app_dev'",
    "VariantName": "Rich dev catalog"
  },
  {
    "ContentFile": "data/public.product_catalog.prod.tabledata",
    "MergeType": "Insert/Update",
    "MatchColumns": "product_id",
    "ShouldApplyExpression": "current_database() <> 'app_dev'",
    "VariantName": "Minimal prod reference set"
  }
]
```

The two gates are mutually exclusive, so exactly one variant applies per target -- a full catalog in dev, a lean reference set everywhere else -- from one table definition.

**Pattern 3 -- additive patch slices (MySQL, same gate, disjoint filters):**

```jsonc
// inside the table file
"DataDelivery": [
  {
    "ContentFile": "data/StatusCodes.core.tabledata",
    "MergeType": "Insert/Update/Delete",
    "MatchColumns": "StatusCodeId",
    "MergeFilter": "Category = 'Core'",
    "ShouldApplyExpression": "DATABASE() = 'app_main'",
    "VariantName": "Core status codes"
  },
  {
    "ContentFile": "data/StatusCodes.regional.tabledata",
    "MergeType": "Insert/Update/Delete",
    "MatchColumns": "StatusCodeId",
    "MergeFilter": "Category = 'Regional'",
    "ShouldApplyExpression": "DATABASE() = 'app_main'",
    "VariantName": "Regional status codes"
  }
]
```

Both deliveries share the same gate -- on `app_main`, both apply. Each is scoped to its own `Category` slice by `MergeFilter`, so the two additive deliveries never fight over the same rows.

> **Warning:** When two or more deliveries apply together to the same table and more than one uses `Insert/Update/Delete`, each delivery's delete pass removes any target row outside its own `MergeFilter` -- including rows another applying delivery just wrote. Give every `Insert/Update/Delete` delivery in a multi-delivery table a `MergeFilter` disjoint from every other applying delivery's filter, as in Pattern 3 above. There is no engine-side guard against overlapping deletes across deliveries; disjoint filters are an authoring responsibility.

A gated-off delivery is logged as skipped, distinct from a delivered or a failed one:

```
    Skipping data delivery for dbo.Orders [Dev/test fixtures] — ShouldApplyExpression evaluated false
```

In WhatIf mode, skipped deliveries are still logged individually with their `VariantName`, exactly as in a real run. Applied deliveries are reported as a single `Would DELIVER: <table>` line for the table, not broken out per delivery.

See [Conditional Application](#conditional-application) for the general `ShouldApplyExpression` behavior (blank/absent evaluates as always-apply, fail-closed error handling). Data delivery gates are evaluated the same way -- once per delivery instead of once per table -- with one difference worth knowing: a component gate (a column's, an index's) has the package's `ScriptTokens` and its `Extensions`-derived tokens resolved into it at load time, while a `DataDelivery.ShouldApplyExpression` gets only the gate vocabulary -- `{{SchemaName}}` on a schema template, `{{ServerMajorVersion}}` and `{{CompatibilityLevel}}` -- so any other `{{Token}}` reaches the server as literal text and fails there. Write the rest in terms of things you can query directly on the target (database/server name, catalog lookups).

### FK-aware delivery

When multiple tables declare `DataDelivery`, SchemaQuench orders them by their declared foreign keys:

- **Pass 1** runs every table whose required (NOT NULL) FK parents are already loaded. Nullable FK columns that point to tables still awaiting delivery are deferred -- the pass-1 merge writes NULL into those columns and records the table for a second pass.
- **Pass 2** revisits each deferred table and back-fills the deferred columns with their actual values, now that every parent row exists.

This is automatic. You don't order the tables yourself; SchemaQuench computes the dependency graph from the `ForeignKeys` arrays in the table JSON. A cycle among NOT NULL foreign keys fails delivery with a clear log message -- break the cycle by making one side nullable, or separate the data load into explicit phases.

### Example

```json
{
  "Name": "[Employee]",
  "Schema": "HumanResources",
  "Columns": [
    { "Name": "[EmployeeID]",   "DataType": "INT IDENTITY(1,1)", "Nullable": false },
    { "Name": "[ManagerID]",    "DataType": "INT",          "Nullable": true },
    { "Name": "[DepartmentID]", "DataType": "INT",          "Nullable": false },
    { "Name": "[FullName]",     "DataType": "NVARCHAR(100)","Nullable": false }
  ],
  "Indexes": [
    { "Name": "[PK_Employee]", "PrimaryKey": true, "Unique": true, "IndexColumns": "[EmployeeID]" }
  ],
  "ForeignKeys": [
    { "Name": "[FK_Employee_Manager]",    "Columns": "[ManagerID]",    "RelatedTable": "[Employee]",   "RelatedColumns": "[EmployeeID]" },
    { "Name": "[FK_Employee_Department]", "Columns": "[DepartmentID]", "RelatedTable": "[Department]", "RelatedColumns": "[DepartmentID]" }
  ],
  "DataDelivery": {
    "ContentFile": "data/HumanResources.Employee.tabledata",
    "MergeType": "Insert/Update",
    "MatchColumns": "[EmployeeID]",
    "MergeDisableTriggers": true
  }
}
```

The self-referential `ManagerID` is nullable, so pass 1 loads every employee with `ManagerID = NULL`, and pass 2 back-fills the manager chain once every row exists. The mandatory `DepartmentID` forces `Department` to deliver first.

### Generating DataDelivery blocks with DataTongs

You don't have to write these blocks by hand. Point DataTongs at a source database with `--ConfigureDataDelivery` and it writes the `DataDelivery` section into each table JSON, including the match columns and merge type -- see [DataTongs -- --ConfigureDataDelivery](datatongs.md#--configuredatadelivery).

---

## Check Constraints

Table-level check constraints in the `CheckConstraints` array. Used when `CheckConstraintStyle` is `"TableLevel"` in `Product.json`, or when a check constraint spans multiple columns.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Constraint name. |
| `Expression` | string | | Boolean SQL expression. |
| `Enforced` | bool | omitted = not managed | **SQL Server, PostgreSQL and MySQL.** `false` keeps the constraint defined but not checked: `NOCHECK CONSTRAINT` on SQL Server, converged in place; `NOT ENFORCED` on PostgreSQL 18 and MySQL 8.0.16, where a check's enforceability is part of its definition, so a change drops and re-creates it. Below PostgreSQL 18 the constraint deploys enforced and the deployment summary records a downgrade (`UnsupportedFeaturePolicy`); below MySQL 8.0.16 the check itself is the downgrade. MariaDB has no such state. Omitted, a new constraint is created with the default and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `Validated` | bool | omitted = not managed | **SQL Server and PostgreSQL.** `false` creates the constraint without checking the rows already in the table (`WITH NOCHECK` on SQL Server, `NOT VALID` on PostgreSQL), which leaves it untrusted. `true` over such a constraint re-checks those rows (`WITH CHECK CHECK CONSTRAINT` / `VALIDATE CONSTRAINT`), and the deploy fails if any violate it -- the engine reporting the truth. A validated constraint cannot be un-validated, so `false` over one changes nothing. Omitted, a new constraint is created validated and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `NotForReplication` | bool | omitted = not managed | **SQL Server only.** `NOT FOR REPLICATION`: the constraint is not checked when a replication agent applies changes. Create-time state, so a declared change drops and re-creates the constraint. Omitted, a new constraint is created without it and an existing one is left as it is, so a package that never mentions it never changes what is on the server; declare it to converge. |
| `NoInherit` | bool | omitted = not managed | **PostgreSQL only.** `NO INHERIT`: child tables do not inherit the constraint. Create-time state, so a change drops and re-creates it. Omitted, a new constraint is created inheritable and an existing one is left as it is. |
| `ShouldApplyExpression` | string | | Conditional inclusion. |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Description` | string | `null` | **PostgreSQL only.** `COMMENT ON CONSTRAINT`. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | `null` | Custom metadata. |

When `CheckConstraintStyle` is `"ColumnLevel"` (the default), single-column check constraints are written as `CheckExpression` on the column instead. Multi-column constraints always use the `CheckConstraints` array.

SchemaTongs reads the state keys back, so a disabled, untrusted, `NOT VALID`, `NO INHERIT` or `NOT FOR REPLICATION` constraint round-trips as it is; a constraint in its ordinary state carries none of them. `Deferrable` and `InitiallyDeferred` on a PostgreSQL check constraint are deprecated: PostgreSQL has never accepted `DEFERRABLE` on a CHECK, the deploy no longer emits it, and `--Validate` stops a package that sets one (`SS-CHK-001`).

### Per-platform behavior

A column-level check is a **round-trip** concern, not just a formatting preference: what a `cast` writes must survive a `quench` and come back the same way on the next `cast`. Each engine's catalog supports that differently.

| Engine | Column-level `CheckExpression` | Notes |
|---|---|---|
| SQL Server | Authored and extracted | A single-column check SQL Server named itself (`CK__Orders__Qty__…`) is the column's `CheckExpression`; a check with a name of its own stays in `CheckConstraints` under that name, even on one column, so the name survives extraction. A second system-named check on the same column is a `CheckConstraints` entry too. |
| PostgreSQL | Authored and extracted | A check named `CK_<table>_<column>` referencing exactly one column extracts onto that column. |
| MariaDB | Authored and extracted | MariaDB names a column-level check after its column, so a check with a column's name is that column's `CheckExpression`: it rides the column definition (`CREATE`, `ADD` and `MODIFY COLUMN` carry it, a `MODIFY` without it removes it) and is never dropped as an undeclared table-level check. `--Validate` stops a `CheckConstraints` entry named like a column (`SS-CHK-002`), which MariaDB itself refuses from 10.11.19 / 11.4.13 / 13.0.2. |
| MySQL | Table-level only | The catalog cannot attribute a check to a column. |

**PostgreSQL -- why the name matters.** PostgreSQL stores a column constraint and a table constraint identically (its documentation calls the column form "only a notational convenience"), so referencing one column is not evidence a check was *authored* column-level. Extraction therefore routes a single-column check onto its column only when it already carries the generated `CK_<table>_<column>` name. A check you named yourself -- `chk_status_positive` -- stays in `CheckConstraints` and keeps that name. This is deliberate: demoting it would rename it to the generated form on the next deploy, dropping and recreating the constraint on every run.

**MySQL -- table-level only.** MySQL's `INFORMATION_SCHEMA.CHECK_CONSTRAINTS` exposes a constraint's name and clause with no link back to a column, so a column-level check cannot be extracted as one -- it would come back table-level and change the package's shape on every cast. Author MySQL checks in the `CheckConstraints` array. (MariaDB names a column-level check after its column, which is the link MySQL lacks -- the row above.)

> **Retired in 2.7.0 on MySQL (and back on MariaDB in 2.8).** A column `CheckExpression` is no longer accepted on MySQL: a package that still carries one fails to load, naming the property and the file, so move it to the table's `CheckConstraints` (the constraint the old alias created was named `CK_<table>_<column>` — keep that name and nothing changes on the server). Nothing is dropped silently: the deploy stops before it does anything.

---

## XML Indexes (SQL Server)

XML index definitions in the `XmlIndexes` array. A primary XML index must be created before secondary XML indexes on the same column.

| Property | Type | Description |
|---|---|---|
| `Name` | string | Index name. |
| `IsPrimary` | bool | `true` for a PRIMARY XML INDEX. |
| `Column` | string | Name of the XML column being indexed. |
| `PrimaryIndex` | string | Name of the primary XML index. Required for secondary indexes. |
| `SecondaryIndexType` | string | `"VALUE"`, `"PATH"`, or `"PROPERTY"`. Required for secondary indexes. |
| `XmlCompression` | bool | **SQL Server 2022+.** Creates the index `WITH (XML_COMPRESSION = ON)`. Each XML index has its own setting: a secondary does not inherit its primary's. A change re-creates the index. Read back where the server reports it, as for the table's `XmlCompression`; below 2022 the clause is suppressed and reported through `UnsupportedFeaturePolicy`. |
| `Selective` | object | **SQL Server 2012 SP1+.** Makes this a selective XML index, which promotes only the paths it lists. See [Selective XML indexes](#selective-xml-indexes). `IsPrimary` and `SecondaryIndexType` do not apply. |
| `ForPath` | string | **SQL Server 2012 SP1+.** Makes this a secondary selective XML index on the named path of the selective index in `PrimaryIndex` (`USING XML INDEX … FOR (path)`). `SecondaryIndexType` does not apply. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Description` | string | The `MS_Description` extended property. Omitted, an existing description is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | Custom metadata. |

### Selective XML indexes

A selective XML index indexes the paths a workload queries instead of the whole document, so it is far smaller than a primary XML index. Declare one with `Selective`, and a secondary on one of its paths with `ForPath`:

```jsonc
// inside the table file
"XmlIndexes": [
  { "Name": "[SXI_Orders_Doc]", "Column": "[Doc]",
    "Selective": {
      "Namespaces": [ { "Prefix": "o", "Uri": "http://example.com/order" } ],
      "Paths": [
        { "Name": "OrderId", "Path": "/o:order/o:id" },
        { "Name": "Customer", "Path": "/o:order/o:customer", "Type": "xs:string", "MaxLength": 40, "SingletonCardinality": true },
        { "Name": "Total", "Path": "/o:order/o:total", "Type": "DECIMAL(10,2)", "SingletonCardinality": true }
      ] } },
  { "Name": "[SXI_Orders_Doc_Total]", "Column": "[Doc]", "PrimaryIndex": "[SXI_Orders_Doc]", "ForPath": "Total" }
]
```

| Property | Type | Description |
|---|---|---|
| `Namespaces` | array | The `WITH XMLNAMESPACES` declarations the paths use: `Prefix` and `Uri`. A namespace with no `Prefix` is the `DEFAULT` namespace. |
| `Paths` | array | **Required.** The promoted paths: `Name` (what a `ForPath` names), `Path` (the XQuery path), and the optional hints below. |
| `Paths[].Type` | string | Omitted, the engine infers the type. An XQuery type (`"xs:string"`, `"xs:double"`, …) or `"node()"` maps the path `AS XQUERY`; anything else is a SQL type (`"NVARCHAR(40)"`, `"DECIMAL(10,2)"`) and maps it `AS SQL`. A SQL type is compared case- and space-insensitively, with the engine's default length or precision when you leave it out. |
| `Paths[].MaxLength` | int | `MAXLENGTH` for an XQuery-typed path. |
| `Paths[].SingletonCardinality` | bool | `SINGLETON`: the path occurs at most once per document. The engine accepts it, and `MaxLength`, only on a typed path. |

The paths and namespaces are compared as sets, so their order does not matter. Any change to them re-creates the index, and its secondaries with it, because SQL Server drops a selective index's secondaries when it drops the index. SchemaTongs extracts them in the order the engine holds them. A column carries at most one selective XML index, which can sit beside an ordinary primary XML index. Below SQL Server 2012 SP1 a selective index and its secondaries are skipped and a downgrade is recorded; so they are on SQL Server 2012 in a database where `sys.sp_db_selective_xml_index` has not turned the feature on (from 2014 it is always on).

---

## Spatial Indexes (SQL Server)

Spatial index definitions in the `SpatialIndexes` array, one `CREATE SPATIAL INDEX` each. SQL Server builds a spatial index on a single `geometry` or `geography` column, and only on a table with a clustered primary key.

```jsonc
// inside the table file
"SpatialIndexes": [
  { "Name": "[SX_Shape]", "Column": "[Shape]", "Tessellation": "GEOMETRY_GRID",
    "BoundingBox": { "XMin": 0, "YMin": 0, "XMax": 500, "YMax": 200 },
    "Grids": { "Level1": "MEDIUM", "Level2": "LOW", "Level3": "HIGH", "Level4": "MEDIUM" },
    "CellsPerObject": 64 },
  { "Name": "[SX_Location]", "Column": "[Location]" }
]
```

| Property | Type | Description |
|---|---|---|
| `Name` | string | Index name. Required. |
| `Column` | string | The `geometry` or `geography` column the index covers. Required. |
| `Tessellation` | string | `GEOMETRY_GRID` or `GEOMETRY_AUTO_GRID` on a geometry column, `GEOGRAPHY_GRID` or `GEOGRAPHY_AUTO_GRID` on a geography column. Omitted, the engine chooses. |
| `BoundingBox` | object | `XMin`, `YMin`, `XMax`, `YMax`. Required on a geometry column, not allowed on a geography column. |
| `Grids` | object | `Level1` to `Level4`, each `LOW`, `MEDIUM` or `HIGH`. Only on the `GRID` schemes; a level left out is `MEDIUM`. |
| `CellsPerObject` | int | 1 to 8192. Omitted, the engine's default: 16 for the `GRID` schemes, 8 for `GEOMETRY_AUTO_GRID`, 12 for `GEOGRAPHY_AUTO_GRID`. |
| `FillFactor` | int | 1 to 100. Omitted, the server's default. |
| `CompressionType` | string | `DATA_COMPRESSION`: `NONE`, `ROW` or `PAGE`. Omitted, the index is created uncompressed. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies. Max 128 characters. |
| `Description` | string | The `MS_Description` extended property. Omitted, an existing description is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | Custom metadata. |

**Only what you declare is compared.** An attribute you leave out is the engine's choice when the index is created, and a later deploy does not compare it, so a definition that names only the column keeps whatever the index has. A declared attribute that differs from the live index drops and re-creates it. A change to the clustered primary key takes the table's spatial indexes with it, since SQL Server will not keep one without the key, and the same deploy puts them back. A spatial index the package stops declaring is dropped, and one it never declared is dropped only with [`DropUnknownIndexes`](configuration.md#dropunknownindexes). Full and [`IndexOnlyTableQuenches`](#template-settings-intent) deploys behave the same. That includes `CompressionType`: left out, an index compressed by hand keeps its compression. SchemaTongs writes it when the index is compressed.

**Before SQL Server 2012** there are no `AUTO_GRID` schemes. A declared `GEOMETRY_AUTO_GRID` or `GEOGRAPHY_AUTO_GRID` index is created with the `GRID` scheme of the same family, with that scheme's defaults for anything not declared, and a downgrade is recorded; a redeploy leaves it as it is. Under `UnsupportedFeaturePolicy` `fail` the deploy is refused instead. See [Engine Version Compatibility](schemaquench.md#engine-version-compatibility).

**Before SQL Server 2012** a spatial index takes no `DATA_COMPRESSION`, on any edition. A declared `CompressionType` is left off, the index is created uncompressed and a downgrade is recorded; under `fail` the deploy is refused, naming the index. From 2012 a spatial index is compressed on every edition, Express included, unlike a rowstore index before 2016 SP1.

`--Validate` checks the column, the scheme's family, the bounding box and the grids before a deploy (`SS-SPX-001` to `SS-SPX-004`).

---

## JSON Indexes (SQL Server)

JSON index definitions in the `JsonIndexes` array, one `CREATE JSON INDEX` each (SQL Server 2025). A JSON index covers one `json` column and the SQL/JSON paths your queries filter on, so queries that filter on those paths with `JSON_VALUE`, `JSON_PATH_EXISTS` or `JSON_CONTAINS` can use the index rather than read every document. SQL Server builds one only on a table with a clustered primary key, and a column takes one JSON index.

```jsonc
// inside the table file
"JsonIndexes": [
  { "Name": "[JX_Orders_Doc]", "Column": "[Doc]", "Paths": [ "$.customer.id", "$.status" ],
    "OptimizeForArraySearch": true },
  { "Name": "[JX_Orders_Audit]", "Column": "[Audit]" }
]
```

| Property | Type | Description |
|---|---|---|
| `Name` | string | Index name. Required. |
| `Column` | string | The `json` column the index covers. Required. |
| `Paths` | array | The `FOR` list: the SQL/JSON paths to index, each starting at `$`. No two may overlap (`$.a` already covers `$.a.b`), and wildcards such as `[*]` are not allowed. Omitted or empty, the whole document (`$`) is indexed. |
| `OptimizeForArraySearch` | bool | `OPTIMIZE_FOR_ARRAY_SEARCH`: also index the elements of arrays, for `JSON_CONTAINS` searches. Omitted, off. |
| `FillFactor` | int | 1 to 100. Omitted, the server's default, and not compared. |
| `CompressionType` | string | `DATA_COMPRESSION`: `NONE`, `ROW` or `PAGE`. Omitted, the index is created uncompressed and its compression is not compared. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies. Max 128 characters. |
| `Description` | string | The `MS_Description` extended property. Omitted, an existing description is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | Custom metadata. |

**The paths are a set, compared as written.** Their order does not matter, but their text does: JSON keys are case-sensitive, so changing `$.status` to `$.Status` is a change, and SQL Server keeps a path exactly as it was written, spacing included. A changed path, column, `OptimizeForArraySearch`, `FillFactor` or `CompressionType` drops and re-creates the index; a `FillFactor` or `CompressionType` you leave out is not compared, so a JSON index someone compressed by hand stays compressed. A change to the clustered primary key takes the table's JSON indexes with it, since SQL Server will not keep one without the key, and the same deploy puts them back. A JSON index the package stops declaring is dropped, and one it never declared is dropped only with [`DropUnknownIndexes`](configuration.md#dropunknownindexes). Full and [`IndexOnlyTableQuenches`](#template-settings-intent) deploys behave the same. SchemaTongs extracts `CompressionType` when the index is compressed.

**Before SQL Server 2025** there are no JSON indexes, and no `json` columns either. A declared JSON index is skipped, the table deploys without it, and a downgrade is recorded; under `UnsupportedFeaturePolicy` `fail` the deploy is refused instead. See [Engine Version Compatibility](schemaquench.md#engine-version-compatibility).

`--Validate` checks the column, one index per column, the paths and the clustered primary key before a deploy (`SS-JSX-001` to `SS-JSX-004`).

---

## Statistics (SQL Server / PostgreSQL)

Custom statistics definitions in the `Statistics` array. SQL Server uses traditional statistics; PostgreSQL uses extended statistics objects.

**SQL Server:**

| Property | Type | Description |
|---|---|---|
| `Name` | string | Statistics name. |
| `Columns` | string | Comma-separated column names. |
| `SampleSize` | byte (0--100) | Sampling percentage. `0` means default sampling. |
| `FilterExpression` | string | Filtered statistics WHERE clause. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | Custom metadata. |

**PostgreSQL** uses extended statistics objects (`CREATE STATISTICS`), with its own properties:

| Property | Type | Description |
|---|---|---|
| `Name` | string | Statistics object name. |
| `Schema` | string | The statistics object's schema, when it is not its table's. Left out, it is created in the table's schema. |
| `Kind` | string | Comma-separated kinds: `ndistinct`, `dependencies`, `mcv`, in any case and order. Omit it for all three, which is PostgreSQL's own default. |
| `StatisticsColumns` | string | Comma-separated columns, or parenthesised expressions for expression statistics (PostgreSQL 14+): `"Status,DateCreated"`, `"(\"Id\" / 1)"`. Compared as a set, not in the order written. |
| `StatisticsTarget` | int | The statistics target (`ALTER STATISTICS … SET STATISTICS n`, PostgreSQL 13+), the sample size `ANALYZE` uses for this object. Omit it and the target is unmanaged: whatever is set stays. Declared, it is applied when the object is created and converged in place when it changes, without re-creating the object. Below 13 it follows the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). SchemaTongs writes it only when someone set one. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. |
| `Description` | string | **PostgreSQL only.** `COMMENT ON STATISTICS`. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |

---

## Change Data Capture (SQL Server)

Change Data Capture records inserts, updates, and deletes into a *change table* managed by SQL Server, so downstream readers can consume what happened rather than poll for differences. A table opts in with `"EnableCDC": true`. The tracked column set is fixed at the moment CDC is enabled, which is what makes schema change interesting: a capture instance created against three columns keeps capturing those three, whatever you do to the table afterwards. SchemaSmith enables and rotates capture only after every column of the table exists, so an instance covers the whole declared table -- computed columns included, whose captured values are always NULL -- and adding a computed column is a column change like any other.

> **Before you start:** CDC must be enabled on the *database* first (`EXEC sys.sp_cdc_enable_db`). SchemaSmith does not do that for you -- it changes retention, cleanup jobs, and storage for every table in the database, which is not a decision one table's package should make. A script in the template's `Before` slot can enable it: SchemaSmith checks the database after that slot runs, so the first deploy of a new or restored database is tracked. Declare `EnableCDC` without it and the table still deploys, but capture is reported as downgraded and named in the deploy log rather than skipped in silence.

SQL Server's answer is to allow **two capture instances per table** so a new one can be stood up beside the old, and SchemaSmith uses exactly that -- but only for a change the instance cannot follow on its own. A capture instance records each column by its position in the table, and SQL Server carries an in-place `ALTER COLUMN` into the change table itself, so most column changes need no rotation:

| Change | Rotates? |
|---|---|
| A column altered in place: type, length, precision or scale, nullability, collation, sparse | No. SQL Server's capture job alters the change table's column to match, so the one instance keeps capturing. |
| A column dropped | No. It stays in the change table and captures NULL from then on. |
| A computed column added, or its expression changed | No. A captured computed column is always NULL, persisted or not, so an instance without it loses nothing. |
| A column option toggled: `NOT FOR REPLICATION`, `ROWGUIDCOL`, a `DataMaskFunction` | No. None of them is captured. |
| A regular column turned into a computed one | No. A captured computed column is always NULL. |
| A column added (other than a computed one) | Yes. Only a new instance captures it. |
| A column replaced rather than altered: an identity added or removed, a column-set change, an `AnsiPadding` change, a computed column turned into a regular one | Yes. The replacement has a new position, which the old instance does not record, so it would capture NULL. |
| `CdcFilegroup`, `CdcSupportsNetChanges` or `CdcIndexName` changed | Yes. Each is fixed per instance. |

When a deploy rotates a tracked table it:

1. Leaves CDC running throughout -- the column work does not interrupt capture.
2. Creates a second capture instance covering the new column set, named `<schema>_<table>_2` when the instance it replaces has the base name `<schema>_<table>`, and the base name otherwise.
3. Leaves the original instance and everything it has captured untouched, and names it in the deploy log along with the command to remove it.

Rotation, and the two-instance checks below, apply only to a table that declares `"EnableCDC": true`. A tracked table that leaves `EnableCDC` out is neither rotated nor checked against the two-instance limit, so a column added to it is not captured; the type-change check below still covers it.

On a deploy (not a `--WhatIf` preview), the same rotation happens whenever a tracked table's newest capture instance does not capture one of the table's stored columns, even when the deploy changed none. A column the instance still captures but the table no longer has is not a reason to rotate. That catches a column a previous deploy added but never got to capture -- because it stopped partway, say -- or one another tool added. A computed column the instance lacks is left alone, for the reason above.

> **Warning: a type change the change table cannot take.** SQL Server applies a column's type change to *every* change table that captures it -- a retired instance you have not yet dropped included -- inside the capture job, after the deploy. When a change table holds values the new type cannot take (a `VARCHAR(50)` narrowed to `VARCHAR(10)` over history with longer values), that fails there, and the capture job stops for the **whole database** until the instance is dropped. A rotation does not avoid it. SchemaSmith tries each in-place type change against the change tables first and refuses the deploy before any existing column is altered (apart from a ledger table's generated columns, which converge earlier), naming the column, the instance and the error. Drain that instance, drop it, and re-run.

> **Action required:** Retiring the old instance is your call, not SchemaSmith's -- only you know when your readers have drained it. Drop it with `EXEC sys.sp_cdc_disable_table @source_schema = N'<schema>', @source_name = N'<table>', @capture_instance = N'<name>'`.

> **Warning:** Because the old instance occupies one of the two slots, a **second** change that rotates (see the table above) has nowhere to go until you drop it. SchemaSmith refuses that deploy, naming the tables at the limit and printing the `sp_cdc_disable_table` command to clear them, with placeholders for the schema, table and instance. A new column, or a changed `CdcFilegroup`, `CdcSupportsNetChanges` or `CdcIndexName`, is refused before any table is created or changed. A replaced column is refused later: before any other existing column is altered or any index or key over a changing column is dropped, but after new tables and columns are created, renames are applied, object scripts without query tokens and `Before` scripts run, temporal versioning is turned off on tables no longer declared temporal, tables removed from the product are dropped, and an existing ledger table's generated-column names, `HIDDEN` flags and view name converge (SQL Server 2022 and later). A change that does not rotate goes ahead at the limit. Drop the drained instance and re-run. If a table's newest instance is missing columns while both slots are in use, the deploy warns instead, naming the table.

Setting `EnableCDC` to `false` disables capture on the table outright, which drops its capture instances and their history. That is a deliberate opt-out rather than a side effect of a schema change, so it takes an explicit `false`: a table that leaves `EnableCDC` out keeps whatever CDC it has, and SchemaTongs writes `EnableCDC` only for a tracked table.

### Where change tables go

By default SQL Server puts a change table (`cdc.<schema>_<table>_CT`) on the database's default filegroup. Production databases usually route change tables to a dedicated filegroup instead, so capture I/O stays off the data files. Set `CdcFilegroup` to do that -- on a table, or on the template as the default for every CDC table in it:

```jsonc
// Template.json -- every EnableCDC table in this template
{ "Name": "Main", "CdcFilegroup": "cdc_fg" }

// A table -- overrides the template for this table only
{ "Schema": "dbo", "Name": "Orders", "EnableCDC": true, "CdcFilegroup": "cdc_fg" }
```

- **The filegroup must already exist.** Like `sp_cdc_enable_db`, creating one is a database-level decision, so SchemaSmith does not do it. A `CdcFilegroup` naming a filegroup the database does not have fails the deploy up front, naming the table and the filegroup, before any table is changed.
- **Changing it rotates, it never moves.** A table whose newest capture instance is on a different filegroup than the one declared gets a new capture instance on the declared filegroup -- the same rotation a column change performs, with the same rules: the old instance and its history are left for you to drain and drop, and if both slots are already in use the deploy is refused before any table is created or changed. A second deploy of the same declaration changes nothing.
- **Unset means unmanaged.** With no `CdcFilegroup` on the table or the template, SchemaSmith leaves an existing change table wherever it is, including one a DBA placed by hand. Removing a declaration is therefore a no-op, not a move back to the default.
- **A rotation keeps its filegroup.** When a column change rotates a table that declares no `CdcFilegroup`, the new instance goes on the same filegroup as the one it replaces.

SchemaTongs extracts `CdcFilegroup` from the newest capture instance, and only when that is not the database's default filegroup -- so a package whose change tables are on the default gains no new key.

### Net changes

A capture instance either supports net changes or it doesn't. With net changes on, SQL Server adds an index to the change table and generates `cdc.fn_cdc_get_net_changes_<instance>`, so a reader can ask for one final row per changed key -- at the cost of extra write work on every captured change. With it off, readers use `cdc.fn_cdc_get_all_changes_<instance>` only. Set `CdcSupportsNetChanges` to choose, on a table or on the template as the default:

```jsonc
// Template.json -- every EnableCDC table in this template
{ "Name": "Main", "CdcSupportsNetChanges": false }

// A table -- overrides the template for this table only
{ "Schema": "dbo", "Name": "Orders", "EnableCDC": true, "CdcSupportsNetChanges": true }
```

- **Unset keeps SQL Server's usual result.** Off for a table created in the same deploy; SQL Server's own default, which is on when the table has a primary key, when CDC is turned on for a table that already exists.
- **A rotation keeps it.** When a column or filegroup change rotates a table that declares no `CdcSupportsNetChanges`, the new instance keeps the value of the one it replaces.
- **Changing it rotates.** SQL Server fixes net changes when a capture instance is created, so a declared value the newest instance doesn't have gets a new capture instance -- the same rotation, with the same rules, as a filegroup change.
- **`true` needs a key.** Net changes identify rows by key, so a table that sets `true` with neither a declared primary key nor a [`CdcIndexName`](#identifying-rows) fails the deploy before CDC is enabled, naming the table.

SchemaTongs extracts `CdcSupportsNetChanges` from the newest capture instance, and only when it is on -- so a package whose instances have net changes off gains no new key.

### Identifying rows

A capture instance identifies a row by the table's primary key unless it is told to use a unique index instead. Set `CdcIndexName` on the table to choose that index -- for a table with no primary key that needs net changes, or one whose readers key on something other than the primary key:

```jsonc
{ "Schema": "dbo", "Name": "Orders", "EnableCDC": true, "CdcSupportsNetChanges": true, "CdcIndexName": "UX_Orders_OrderNumber",
  "Indexes": [ { "Name": "UX_Orders_OrderNumber", "Unique": true, "IndexColumns": "[OrderNumber]" } ] }
```

- **It must be a declared unique index over `NOT NULL` columns.** That is what SQL Server accepts, so a `CdcIndexName` that names no declared index, a non-unique one, or one with a nullable key column fails the deploy before CDC is enabled, naming the table and the problem. The index may be new in the same deploy: capture is enabled after indexes are created.
- **Unset keeps the primary key.** With no `CdcIndexName`, SQL Server uses the primary key, and a rotation keeps whatever index the instance it replaces uses -- including one a DBA chose by hand.
- **Changing it rotates.** A capture instance's index is fixed when it is created, so a declared index the newest instance doesn't use gets a new capture instance -- the same rotation, with the same rules, as a filegroup change.
- **The index an instance uses stays put.** SQL Server will not drop an index any capture instance identifies rows by, and renaming one leaves the instance naming an index that no longer exists. So a deploy that would drop, rename, or redefine such an index -- the primary key included -- is refused before any index is touched, naming the index and the capture instance. To move off it: set `CdcIndexName` to another unique index and deploy, drain the old instance and drop it, then make the change.

SchemaTongs extracts `CdcIndexName` from the newest capture instance when it uses an index other than the primary key, so a package whose instances use the primary key gains no new key.

---

## Change Tracking (SQL Server)

Change tracking answers a narrower question than [Change Data Capture](#change-data-capture-sql-server): *which rows changed since the version you last saw*, rather than a full history of what each change was. It is lighter, and it is the right tool when a downstream reader only needs to re-fetch the rows that moved. A table opts in with `"EnableChangeTracking": true`.

> **Before you start:** Change Tracking must be enabled on the *database* first (`ALTER DATABASE <db> SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 2 DAYS, AUTO_CLEANUP = ON)`). SchemaSmith does not do that for you -- it sets retention and auto-cleanup for every table in the database. As with CDC, a `Before` script can enable it and the first deploy is tracked. Declare `EnableChangeTracking` without it and the table still deploys, but tracking is reported as downgraded and named in the deploy log rather than skipped in silence.

The table also needs a **primary key** -- SQL Server refuses to enable change tracking without one. SchemaSmith enables tracking after it creates the table's indexes and constraints, so a primary key declared in the same package is already in place.

### Tracking which columns changed

`"TrackColumnsUpdated": true` records *which columns* changed rather than only that the row did, which lets a reader skip rows whose relevant columns are untouched. It costs extra tracking storage, so it is off by default.

> **Warning:** SQL Server has no in-place alter for this option -- changing it requires disabling and re-enabling change tracking, which **discards the tracking baseline**. Every consumer of that table must then re-synchronize in full, and `CHANGE_TRACKING_MIN_VALID_VERSION` reports the new baseline. SchemaSmith performs the change because you asked for it, and names the table and the consequence in the deploy log so the resynchronization is not a surprise.

Setting `EnableChangeTracking` to `false` disables tracking on the table, which likewise discards its tracking information. Leaving it out does not: a table that does not mention it keeps whatever tracking it has, so tracking enabled outside the package survives a deploy.

### Not the full-text option

Full-text indexes carry an unrelated option also spelled `ChangeTracking`, with values `AUTO`, `MANUAL`, and `OFF` -- it governs how a full-text index refreshes, and has nothing to do with table change tracking. See [Full-Text Index (SQL Server)](#full-text-index-sql-server).

---

## FILESTREAM (SQL Server)

FILESTREAM stores a `VARBINARY(MAX)` column's value as a file on an NTFS filegroup instead of in the row, which suits large blobs — documents, images, media — that you want in the database's transactional and backup story without paying for them in every row read. Declare it with `"FileStream": true` on the column.

> **Before you start:** FILESTREAM must be enabled on the *server* (a Windows-level setting plus `sp_configure 'filestream access level'`) and the *database* must have a FILESTREAM filegroup. SchemaSmith creates neither — the server setting is not reachable from T-SQL at all, and creating the filegroup means choosing a filesystem path on the target, which belongs to whoever owns the database. Without them the column still deploys, as a plain `VARBINARY(MAX)`, and the storage change is reported as downgraded rather than applied in silence.

FILESTREAM is a Windows-only SQL Server feature — it is not supported on SQL Server on Linux at any version.

### The ROWGUIDCOL requirement is stricter than it looks

SQL Server requires the table to carry a non-null `UNIQUEIDENTIFIER` column with the `ROWGUIDCOL` property, **covered by a single-column PRIMARY KEY or UNIQUE constraint**. The part that catches people out:

| Covering the ROWGUIDCOL column with… | Accepted? |
|---|---|
| `"PrimaryKey": true` | yes |
| `"UniqueConstraint": true` | yes |
| `"Unique": true` (a unique *index*) | **no** |
| nothing | no |

A unique index looks equivalent and is not. Declare the covering index entry with `"UniqueConstraint": true`, and declare the ROWGUIDCOL column itself as part of its `DataType` — `"DataType": "UNIQUEIDENTIFIER ROWGUIDCOL"` — the same way `IDENTITY` is declared.

SchemaSmith does not invent the ROWGUIDCOL column for you. A column it added by itself would appear in no package and vanish on the next extract-and-redeploy round trip. Declaring FILESTREAM without a usable one fails with a message naming the exact package change to make, rather than SQL Server's error 5505, which mentions ROWGUIDCOL but never the constraint-versus-index distinction.

```json
{
  "Schema": "[dbo]",
  "Name": "[Document]",
  "Columns": [
    { "Name": "[Id]", "DataType": "INT", "Nullable": false },
    { "Name": "[RowGuid]", "DataType": "UNIQUEIDENTIFIER ROWGUIDCOL", "Nullable": false, "Default": "NEWID()" },
    { "Name": "[Content]", "DataType": "VARBINARY(MAX)", "Nullable": true, "FileStream": true }
  ],
  "Indexes": [
    { "Name": "[PK_Document]", "IndexColumns": "[Id]", "PrimaryKey": true, "Unique": true },
    { "Name": "[UQ_Document_RowGuid]", "IndexColumns": "[RowGuid]", "UniqueConstraint": true }
  ]
}
```

### Choosing the filegroup

`FileStreamFileGroup` names the table's `FILESTREAM_ON` filegroup. Leave it unset and the table uses the database's default FILESTREAM filegroup. It is effectively immutable: SQL Server refuses to reassign a table that already has one, so a declared name that differs from the deployed one fails rather than being quietly ignored — the same posture [`FileGroup`](#sql-server-sqlservertable) takes.

Note that dropping the last FILESTREAM column does **not** release the table's FILESTREAM filegroup assignment; the binding outlives the columns.

---

## Full-Text Index (SQL Server)

SQL Server allows one full-text index per table. Declare it as a single `FullTextIndex` object -- or as an **array of conditional variants** when different targets need different definitions, such as a different full-text catalog per region. At deploy time, each variant's `ShouldApplyExpression` runs against the target and the matching variant deploys.

| Property | Type | Description |
|---|---|---|
| `FullTextCatalog` | string | Name of the full-text catalog. |
| `KeyIndex` | string | Name of the unique index used as the full-text key. |
| `ChangeTracking` | string | `"OFF"`, `"MANUAL"`, or `"AUTO"`. |
| `StopList` | string | Name of a full-text stop list. |
| `Columns` | string | Comma-separated column specification, e.g. `"[Title],[Body] TYPE COLUMN [BodyType] LANGUAGE 1033 STATISTICAL_SEMANTICS"`. Each entry is a bracketed column name, optionally followed by `TYPE COLUMN [col]` (the column holding the document's file extension for a binary column), `LANGUAGE <lcid>` (the word breaker to tokenize with), and `STATISTICAL_SEMANTICS` (semantic key phrase and document similarity indexing). Order matters -- SQL Server expects exactly that sequence. |
| `ShouldApplyExpression` | string | Boolean SQL expression evaluated on the target; the index (or variant) applies only when it is true. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | Custom metadata. |

**Variant rules:**

- **One match per target.** With more than one variant, *every* variant must declare a `ShouldApplyExpression`, and those expressions must be mutually exclusive on any given target. Two variants matching the same target fails the deployment with a clear error.
- **No match means none.** When no variant matches a target, the table behaves as if no full-text index were declared there -- any existing full-text index is removed.
- **No-op when unchanged.** When the deployed index already matches the selected variant, re-deployment performs no full-text work: no drop, no repopulation.
- **`LANGUAGE` extracts only when it differs from the column default.** SchemaTongs omits `LANGUAGE` for a column already indexed in the language its collation implies, so extracted packages stay uncluttered. A column with no collation (a binary document column indexed through `TYPE COLUMN`) always extracts its `LANGUAGE`, because it has no implied default to fall back on. Declared without one, such a column takes the server's default full-text language, and a deploy compares it that way, so a hand-written `"[Resume]"` and an extracted `"[Resume] LANGUAGE 1033"` both leave an index at the default language alone.
- **`STATISTICAL_SEMANTICS` needs the semantic database.** The clause requires SQL Server 2012 or later with the Semantic Language Statistics Database installed and registered on the instance; without it the server rejects the index with "semantic functionality is not available." SchemaSmith deploys and compares the clause on every supported SQL Server encoding, so declaring it does not force a rebuild on each deploy.

> **Note:** When no variant matches a target, an existing full-text index on that table is dropped -- the absence of a match is treated as "no full-text index here," not "leave it alone."

```jsonc
// inside the table file
"FullTextIndex": [
  {
    "FullTextCatalog": "[Catalog_ProdEast]",
    "KeyIndex": "[PK_Documents]",
    "Columns": "[Title],[Body]",
    "ShouldApplyExpression": "EXISTS (SELECT 1 FROM dbo.RegionConfig WHERE Region = 'East')"
  },
  {
    "FullTextCatalog": "[Catalog_ProdWest]",
    "KeyIndex": "[PK_Documents]",
    "Columns": "[Title],[Body]",
    "ShouldApplyExpression": "EXISTS (SELECT 1 FROM dbo.RegionConfig WHERE Region = 'West')"
  }
]
```

To move existing databases to a new definition one maintenance window at a time -- a new catalog, say -- declare both definitions as variants gated on what is deployed. See [Staged rollouts](../guide/09-power-workflows.md#staged-rollouts).

---

## Full-Text Indexes (MySQL)

MySQL allows **multiple** full-text indexes per table, so the property is `FullTextIndexes` (an array).

| Property | Type | Description |
|---|---|---|
| `Name` | string | Index name. |
| `Columns` | string | Comma-separated column names. |
| `Parser` | string | Optional parser name (e.g., `"ngram"`). |
| `Description` | string | The index's `COMMENT`. See [Descriptions](#descriptions). |
| `Comment` | string | **Deprecated** alias of `Description`. Still deploys; `--Validate` reports it (`SS-DESC-002`). |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | Custom metadata. |

A full-text index is created by every deploy, with or without `IndexOnlyTableQuenches`, and it is never dropped as unknown or removed while the package declares it. One whose `Columns` or `Description` changes is dropped and created again, since a full-text index cannot be altered in place. The `Parser` is used when the index is created but is not compared afterwards: MySQL and MariaDB report it only in `SHOW CREATE TABLE`. To change the parser of an existing index, rename the index or drop it.

On MariaDB 10.4 and later, a full-text index the deploy adds to a table that already holds rows is built with `ALGORITHM=COPY`. Those versions build a full-text index added in place to an InnoDB table that has, or once had, a full-text index without the rows already in the table, so every search misses them until the table is rebuilt. The copy rebuilds the whole table, so it takes time and space in proportion to the table and blocks writes to it while it runs. An empty table is built in place as before, and the deploy log names each index built by copying. MariaDB 10.2 and 10.3 and MySQL are not affected.

---

## Exclude Constraints (PostgreSQL)

PostgreSQL exclusion constraints are declared in the `ExcludeConstraints` array.

| Property | Type | Description |
|---|---|---|
| `Name` | string | Constraint name. |
| `AccessMethod` | string | Index access method backing the constraint (e.g., `"gist"`). |
| `ExcludeColumns` | array | One or more `{ "Column", "Operator" }` pairs. A `Column` may carry a `COLLATE` and an operator class exactly as an index key does (see [PostgreSQL index extras](#postgresql-index-extras)). |
| `IncludeColumns` | string | Comma-separated covering columns (`INCLUDE`) on the constraint's backing index. |
| `StorageParameters` | object | The backing index's `WITH (...)` options as `{ "key": "value" }`. There is no `FillFactor` property here, so `fillfactor` is an ordinary entry. A change replaces the constraint. |
| `Tablespace` | string | The backing index's tablespace (`USING INDEX TABLESPACE`). Omit it to leave placement unmanaged. |
| `FilterExpression` | string | Optional WHERE clause. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Deferrable` | bool | Whether the constraint is deferrable. |
| `InitiallyDeferred` | bool | Whether the constraint defers by default. |
| `Description` | string | `COMMENT ON CONSTRAINT`. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | Custom metadata. |

### Example -- non-overlapping reservation periods

```json
{
  "Name": "no_overlapping_reservations",
  "AccessMethod": "gist",
  "ExcludeColumns": [
    { "Column": "room_id",        "Operator": "="  },
    { "Column": "reserved_period", "Operator": "&&" }
  ]
}
```

---

## Row-Level Security Policies (PostgreSQL)

Row-level security policies are declared in the `Policies` array on a PostgreSQL table.

`RowLevelSecurity` and `Policies` are two halves of one feature. Enabling row-level security without
declaring a policy denies everything: PostgreSQL returns no rows to any user except the table owner. If a
table has `RowLevelSecurity` set, it needs at least one permissive policy to be readable.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | -- | Policy name. Required, and unique per table. |
| `Permissive` | string | `"PERMISSIVE"` | `"PERMISSIVE"` policies are OR-ed together; `"RESTRICTIVE"` policies are AND-ed on top of them. A table with only restrictive policies still returns nothing, because none of them grant access in the first place. |
| `Command` | string | `"ALL"` | Which statement the policy governs: `"ALL"`, `"SELECT"`, `"INSERT"`, `"UPDATE"`, or `"DELETE"`. |
| `Roles` | string | `"PUBLIC"` | Comma-separated roles the policy applies to. Roles are not created by SchemaSmith -- naming one that does not exist fails with PostgreSQL's own error. |
| `UsingExpression` | string | `null` | The `USING` expression: which existing rows are visible. Omit for an INSERT-only policy, where PostgreSQL does not accept one. |
| `WithCheckExpression` | string | `null` | The `WITH CHECK` expression: which new or updated rows are allowed. When omitted on a policy that has `UsingExpression`, PostgreSQL applies the `USING` expression to writes as well. |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion. |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Description` | string | `null` | `COMMENT ON POLICY`. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `Extensions` | object | `{}` | Custom metadata. |

**Policies are dropped when they leave the package**, and unlike indexes and statistics there is no opt-out
flag. A policy left behind after it stops being declared is a live access-control rule that nobody
declared -- a stronger reason to converge than exists for a performance object.

**Every part of a policy converges.** A declared policy that is missing is created and one no longer declared
is dropped. An edited `UsingExpression` or `WithCheckExpression` is applied in place with `ALTER POLICY`, so
there is never a moment where the table has row-level security on and the rule missing, and a hand edit to the
live policy is put back the same way. A change to `Permissive`, `Command` or `Roles`, or adding or removing a
whole clause (which `ALTER POLICY` cannot express), drops and re-creates the policy.

PostgreSQL stores these expressions in its own form -- `tenant = current_user` comes back as
`(tenant = (CURRENT_USER)::text)` -- so SchemaQuench compares them through
[expression change detection](schemaquench.md#expression-change-detection) rather than by text, and a policy
you have not changed is left alone. On the first deploy after upgrading to a version with this behaviour, a
policy whose declared text differs from PostgreSQL's rendering has no record yet and is re-applied once with
`ALTER POLICY`: the same rule, applied again, and then recorded.

### Example -- tenant isolation

```json
{
  "Schema": "public",
  "Name": "invoice",
  "RowLevelSecurity": true,
  "Policies": [
    {
      "Name": "tenant_read",
      "Command": "SELECT",
      "Roles": "app_reader",
      "UsingExpression": "tenant_id = current_setting('app.tenant_id')::int"
    },
    {
      "Name": "tenant_write",
      "Command": "INSERT",
      "Roles": "app_writer",
      "WithCheckExpression": "tenant_id = current_setting('app.tenant_id')::int"
    }
  ]
}
```

---

## Indexed View JSON Format (SQL Server)

Indexed views are defined as JSON files in the `Indexed Views/` directory of each template. Each file defines one indexed view.

| Property | Type | Description |
|---|---|---|
| `Name` | string | View name. |
| `Schema` | string | Schema name. Defaults to `"dbo"`. |
| `Definition` | string | The complete view definition SQL (the SELECT statement). |
| `Description` | string | The view's `MS_Description` extended property. See [Descriptions](#descriptions). |
| `Indexes` | array | Indexes on the view. An indexed view must have a unique clustered index. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | Custom metadata. |

### Example

```json
{
  "Name": "[vw_ProductInventory]",
  "Schema": "[Production]",
  "Definition": "SELECT p.ProductID, p.Name, SUM(i.Quantity) AS TotalQuantity, COUNT_BIG(*) AS CountRows FROM Production.Product p INNER JOIN Production.ProductInventory i ON p.ProductID = i.ProductID GROUP BY p.ProductID, p.Name",
  "Indexes": [
    {
      "Name": "[IX_vw_ProductInventory]",
      "Unique": true,
      "Clustered": true,
      "IndexColumns": "[ProductID]"
    }
  ]
}
```

---

## Declared and Scripted Objects

Four object types accept two authoring forms, and choosing between them is the same decision every time. A
**declared** object is a `.json` file: SchemaSmith compares it against the database on each deploy, converges
it when it differs, and leaves it in place when it leaves the package (scheduled events are the exception: see
the table below). A **scripted** object is a `.sql` file in
the same folder: it is never compared with a declaration and never removed by absence, and it runs on every deploy -- except a scripted event, which runs again only when its text or the event on the server has changed (see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts)). Both forms are
supported, both can live in one package, and existing scripted packages need no change.

| Object type | Folder | Engine |
|---|---|---|
| Sequences | `Sequences/` | PostgreSQL / SQL Server / MariaDB |
| Domain types | `Domain Types/` | PostgreSQL |
| Enum types | `Enum Types/` | PostgreSQL |
| Scheduled events | `Events/` | MySQL / MariaDB |

> **Why the declared form exists.** None of these objects has a `CREATE OR REPLACE`, so the scripted form is
> always a *guarded* `CREATE` — and a guard only helps the first time. Once the object exists the guard
> skips, so editing the value list, the `CHECK`, or the event body in the `.sql` changes nothing on every
> later deploy, while the run still reports success. That is the failure the declared form removes: it is not
> a matter of taste, it is the difference between an edit that lands and one that silently does not.

**Declaring the same object both ways is a conflict**, because the scripted form re-runs and undoes what the
declared form just converged. Where SchemaSmith can detect it, [`--Validate`](validate.md) reports it — for
scheduled events, as `SS-EVT-001`.

### Where convergence stops

Every declared type draws a boundary, and it is drawn in the same place for the same reason: SchemaSmith
converges the object's *definition*, and refuses where converging would destroy data or is impossible in the
engine. Each is documented in full in its own section below.

| Object | Converged | Where it stops, and why |
|---|---|---|
| Sequence | type, increment, bounds, cache | **The current position is never managed** — it records which numbers were handed out, so it is data, not schema. On SQL Server the type and the start cannot be altered: a changed type, or a range that leaves out the start or current value, is refused, and `Start` applies at creation |
| Domain type | `CHECK`, default, nullability | **A base-type or collation change is refused** — PostgreSQL has no `ALTER DOMAIN … TYPE` or `… COLLATE`; it is a syntax error, not an unsupported operation |
| Enum type | added values, ordering | **Removing a value is reported, never performed** — PostgreSQL cannot remove one without recreating the type, which would drop every column using it |
| Scheduled event | schedule, body, status | **Removal reaches only events SchemaSmith created**, and only with `DropEventsRemovedFromProduct` on — one made by hand is never touched |

## Sequence JSON Format (PostgreSQL, SQL Server, MariaDB)

Sequences live in the `Sequences/` directory of each template, which accepts both `.json` (declared and converged) and `.sql` (scripted, exactly as before). The PostgreSQL form is below; MariaDB's differences follow it.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Sequence name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `DataType` | string | `"bigint"` | `smallint`, `integer` or `bigint`. |
| `Start` | long | `null` | The value the sequence starts from **when it is created**. This is not the current value — see below. |
| `Increment` | long | `1` | Step between values. Negative for a descending sequence. |
| `MinValue` | long | `null` | Omit for the type's natural minimum. |
| `MaxValue` | long | `null` | Omit for the type's natural maximum. |
| `Cache` | long | `1` | Values pre-allocated per session. Higher is faster but leaves larger gaps after a crash. |
| `Cycle` | bool | `false` | Wrap to `MinValue` after `MaxValue` instead of erroring. |
| `Description` | string | `null` | `COMMENT ON SEQUENCE` on PostgreSQL; the sequence's `COMMENT` on MariaDB. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](#descriptions). |
| `PersistenceType` | string | `null` | **PostgreSQL 15+.** `Unlogged` for a sequence that skips the write-ahead log, or `Logged`. Left out, a new sequence is created logged and an existing one's persistence is not changed. Below 15 the clause is dropped under the [unsupported-feature policy](schemaquench.md#version-adaptive-code-generation). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: a sequence whose predicate is false on the target is left out of that deploy. See [Conditional Application](#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**The current value is never managed.** A sequence's position records which numbers have already been handed out, so it is data rather than schema. If a deploy reset it, the next insert would re-issue keys already in use. `Start` only applies when the sequence is created; SchemaSmith never issues `RESTART`, and extraction never captures the current value.

**Sequences the engine owns are not managed here.** A `serial` or `IDENTITY` column generates its own sequence, which belongs to that column's declaration; those are excluded from extraction.

```json
{
  "Name": "invoice_number_seq",
  "Schema": "public",
  "DataType": "bigint",
  "Start": 1000,
  "Increment": 1,
  "Cache": 1,
  "Cycle": false
}
```

**MariaDB** (10.3 and later; MySQL has no sequence at any version) declares the same properties with these differences: there is no `Schema`, because a MariaDB schema is the database; `DataType` is an integer type (`tinyint`, `smallint`, `mediumint`, `int` or `bigint`, optionally `unsigned`) and needs MariaDB 11.5, below which every sequence is a signed `bigint` and another type is recorded as a downgrade; `Cache` defaults to `1000`, as it does in MariaDB; and an omitted `Start`, `MinValue` or `MaxValue` is left to the engine at creation and never compared afterwards. `ShouldApplyExpression`, `VariantName`, `Description` and `Extensions` work as they do on PostgreSQL; changing the `Description` of an existing sequence, like any change to it, discards the values its sessions have cached, so the next value skips ahead. Lowering `MaxValue` below the position a running sequence has already reserved (its cache, 1000 values by default) is the one attribute change the engine does not take quietly: a cycling sequence wraps to `MinValue` on its next value and a non-cycling one errors, which is MariaDB's rule rather than SchemaSmith's. A column that defaults to a sequence is declared with the bare name, `nextval(`invoice_number_seq`)`, which is how SchemaTongs writes it: the catalog qualifies it with the database, and a package has to deploy to any database.

**SQL Server** (2012 and later) declares the same properties with these differences. `Schema` defaults to `dbo`.
`DataType` is `tinyint`, `smallint`, `int`, `bigint`, or `decimal(p)` / `numeric(p)` with up to 38 digits; a
user-defined alias type is accepted and compared as its base type, which is what SQL Server records for a sequence,
so extraction writes the base type. `Start`, `MinValue` and `MaxValue` take any whole number the type holds, 38 digits
included. An omitted `MinValue` or `MaxValue` is the type's bound, an omitted `Cache` is SQL Server's default cache,
and `0` means `NO CACHE`; each is converged back to that. `Description` is the `MS_Description` extended property.
Two attributes cannot be changed after creation, because `ALTER SEQUENCE` has no `AS` and no `START WITH`: a changed
`DataType` is refused, naming the sequence, and a different `Start` is reported and left as it is. SQL Server also
keeps a sequence's start value inside its range for life, so a `MinValue` above the start, or a range that leaves out
the current value, is refused before anything is altered; change such a sequence with a migration script. Below SQL
Server 2012 a declared sequence is skipped under the unsupported-feature policy.

```json
{
  "Schema": "billing",
  "Name": "InvoiceNumbers",
  "DataType": "decimal(18)",
  "Start": 100000,
  "Increment": 1,
  "Cache": 50
}
```

```json
{
  "Name": "invoice_number_seq",
  "Start": 1000,
  "Increment": 1,
  "Cache": 1000,
  "Cycle": false
}
```

---

## Domain Type JSON Format (PostgreSQL)

Domain types live in the `Domain Types/` directory of each template, which accepts **both** forms — `.json` (declared and converged) and `.sql` (scripted, exactly as before).

**Declaring a domain fixes a real trap.** There is no `CREATE OR REPLACE DOMAIN`, so a scripted domain is a guarded `CREATE DOMAIN` — and once the domain exists that guard skips. Editing the `CHECK` in the `.sql` file changes nothing at all, on every deploy, forever, and the run reports success. A declared domain is compared against the server and converged.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Domain name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `DataType` | string | | The underlying type, with its modifier where it has one — `integer`, `character varying(20)`, `numeric(10,2)`. Required. **Create-time only** — see below. |
| `NotNull` | bool | `false` | Converges in place via `ALTER DOMAIN … SET/DROP NOT NULL`. |
| `Default` | string | `null` | Default applied to a column of this domain that declares no default of its own. Converges in place. |
| `CheckConstraints` | array | `[]` | Named `CHECK` constraints — `{ "Name": "...", "Expression": "VALUE > 0" }`. Write the predicate alone, without the surrounding `CHECK (…)`. `"Validated": false` adds the constraint `NOT VALID`, so the values already stored in the domain's columns are not checked; `true` over such a constraint validates it and the deploy fails if any value violates it. Omitted, a new constraint is validated and an existing one is left as it is. Each entry may carry its own `Extensions`. |
| `Collation` | string | `null` | The domain's collation when it differs from the base type's, such as `"C"`; one in another schema is written delimited, as `"sales"."ci"`. Create-time only: PostgreSQL cannot alter it, so a change is refused rather than attempted. Leave it out and it is not checked. |
| `Description` | string | `null` | `COMMENT ON DOMAIN`. See [Descriptions](#descriptions). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: a domain whose predicate is false on the target is left out of that deploy. See [Conditional Application](#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**Constraints converge as a set.** One the package declares and the server lacks is added; one the server has and the package no longer declares is dropped. Dropping is safe here in a way removing an enum value is not — it removes a validation rule, destroys no data, and cascades to nothing.

**Adding a constraint validates the data already there** and fails if any existing row violates it, naming the offending column. That is PostgreSQL protecting you, and SchemaSmith does not work around it.

**A base-type change is refused, not applied.** PostgreSQL has no `ALTER DOMAIN … TYPE` — it is a syntax error, not an unsupported operation — so the only way to deliver one is to drop the domain, which drops every column typed by it. SchemaSmith names both the declared and the deployed type and stops. Change it with a migration script.

**Name your constraints.** PostgreSQL generates a name (`<domain>_check`, then `_check1`, …) when one is declared without it, and the name is the identity used for comparison. Extraction always emits a name.

```json
{
  "Name": "positive_amount",
  "Schema": "public",
  "DataType": "numeric(10,2)",
  "NotNull": true,
  "Default": "0",
  "CheckConstraints": [
    { "Name": "positive_amount_nonneg", "Expression": "VALUE >= 0" }
  ]
}
```

---

## Enum Type JSON Format (PostgreSQL)

Enum types live in the `Enum Types/` directory of each template, which accepts **both** forms — `.json` (declared and converged) and `.sql` (scripted, exactly as before).

**Declaring an enum fixes a real trap.** A scripted enum is created by a guarded `CREATE TYPE`; once the type exists that guard skips, so editing the value list in the `.sql` file does nothing at all — silently, and on every future deploy. A declared enum has its value list compared, and missing values are added.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Type name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `Values` | array of string | | The labels, **in order**. Required. |
| `Description` | string | `null` | `COMMENT ON TYPE`. See [Descriptions](#descriptions). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: an enum whose predicate is false on the target is left out of that deploy. See [Conditional Application](#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**Order matters.** PostgreSQL sorts and compares enum values by declared position, not alphabetically, so a value you add in the middle of the list is added in the middle of the type — not appended.

**Removing a value is reported, not performed.** PostgreSQL cannot remove or reorder an enum value without recreating the type, which would mean dropping every column that uses it. A value the package no longer lists is left in place and named in the deploy log and the change manifest, so the divergence is visible rather than silent.

```json
{
  "Name": "order_status",
  "Schema": "public",
  "Values": [ "draft", "submitted", "shipped", "cancelled" ]
}
```

---

## Partitioning (MySQL / MariaDB)

MySQL and MariaDB carry a table's partition definition in the table DDL itself — there is no separate scheme object to point at, the way SQL Server has one — so the package carries the whole definition.

| Property | Type | Default | Description |
|---|---|---|---|
| `Method` | string | | `RANGE`, `LIST`, `HASH`, `KEY`, `LINEAR HASH`, `LINEAR KEY`, `RANGE COLUMNS`, `LIST COLUMNS` or, on MariaDB, `SYSTEM_TIME`. Required. The `LINEAR` forms place rows by a powers-of-two algorithm and take a `PartitionCount` like `HASH` and `KEY`. The `COLUMNS` forms take a column **list** rather than an expression and compare values column by column. |
| `Expression` | string | | The partitioning expression (`Id`, `YEAR(created)`), or a comma-separated column list for the `COLUMNS` methods. Required for every method but `SYSTEM_TIME`, which has none ([`--Validate`](validate.md) reports a missing one as `SS-PART-007`). |
| `PartitionCount` | int | `null` | `HASH`, `KEY` and their `LINEAR` forms: how many partitions to spread across, named `p0`, `p1`, ... by the engine. On MariaDB `SYSTEM_TIME`, the history partitions and the current one together (see below). `RANGE` and `LIST` name each partition individually instead, and so may a `HASH`, `KEY` or `SYSTEM_TIME` table, in `Partitions`. |
| `KeyAlgorithm` | int | `null` | `KEY` and `LINEAR KEY` only: `ALGORITHM = 1` or `2`, the default. It decides which partition a row lands in, so a table created with `1` (MySQL 5.1's hashing) carries it, and extraction writes it. Not compared on a deployed table: the engines report it only in `SHOW CREATE TABLE`. |
| `Subpartitioning` | object | `null` | `RANGE` and `LIST` only: `{ "Method": "HASH", "Expression": "Id", "Count": 2 }` splits every partition again, by `HASH`, `KEY` or a `LINEAR` form, into `Count` subpartitions that the engine names `<partition>sp0`, `<partition>sp1`, ... |
| `SystemTime` | object | `null` | `SYSTEM_TIME` only: how the history is split. `Interval` (`"1 MONTH"`) with an optional `StartsAt` (`"2026-01-01 00:00:00"`), or `Limit` (a row count); `Auto: true` lets the engine add history partitions as they fill. See [History partitioning](#history-partitioning-mariadb). |
| `Partitions` | array | `[]` | **In declared order.** Each entry is `{ "Name": "...", "Values": "...", "Comment": "..." }`. `Values` is what follows `VALUES LESS THAN` for `RANGE` (a value, a tuple for `RANGE COLUMNS`, or `MAXVALUE`) or `VALUES IN` for `LIST`, and `HISTORY` or `CURRENT` for `SYSTEM_TIME`; a `HASH` or `KEY` partition has none. `Comment` is optional. |

**Order is part of the definition.** `RANGE` boundaries must ascend, and the engine rejects a definition where they do not, so the list is written and read in declared order rather than sorted.

**Applied when the table is created; a change on a deployed table is refused.** `ALTER TABLE … PARTITION BY` rewrites every row, and comparing two layouts cannot tell you whether a split or a merge was intended — so a declaration that disagrees with the deployed table names both and stops, rather than repartitioning your data on the strength of an edited file. Repartition manually, or correct the declaration to match.

**The comparison ignores backticks, whitespace and case**, because the engines do not agree on how they report a partition expression back: MySQL 5.7 returns the text you wrote, while MySQL 8, MariaDB 10.2 and MariaDB 11.4 all return a rewritten form (`year(`dt`)`). Without normalising, the same package would deploy on one engine and be refused on another.

**Named `HASH` and `KEY` partitions are compared by name, and their number never changes.** Every row's partition depends on how many there are, so adding or removing one rehashes the table: a declaration with a different count is refused, as a changed `PartitionCount` is.

**Subpartitioning is part of the scheme.** A changed method, expression or `Count` is refused like a changed `Method`. Subpartitions the table names itself (`SUBPARTITION s0`) are not modelled: SchemaTongs reports such a table and skips it rather than writing names a deploy would not create.

**A changed partition `Comment` is reported, not applied.** The engine changes a partition's comment only by reorganizing the partition, which rewrites its rows, so the deploy logs a warning naming the partition and both comments and leaves the table as it is. A partition added above the deployed maximum is created with its comment. Per-partition options other than the comment (`DATA DIRECTORY`, `ENGINE`, `MAX_ROWS`, `MIN_ROWS`) are not modelled: a partition is created with the table's.

**MySQL requires every `UNIQUE` and `PRIMARY KEY` to contain every partitioning column, whole.** That is the engine's rule, not SchemaSmith's: a key that leaves a partitioning column out, or holds only a prefix of it (`` `code`(10) ``), fails with error `1503`. [`--Validate`](validate.md) reports it first (`SS-PART-005`) where the method names its columns, as `KEY` and the `COLUMNS` forms do.

**A partitioned InnoDB table has no foreign keys**, in either direction: the engines refuse a foreign key on a partitioned table and one that references it, and `--Validate` reports both (`SS-PART-008`). MySQL also refuses to rename a column the partitioning uses (`SS-PART-009`); MariaDB renames it.

```json
{
  "Name": "`order_history`",
  "Columns": [
    { "Name": "`Id`", "DataType": "int", "Nullable": false },
    { "Name": "`Placed`", "DataType": "date", "Nullable": false }
  ],
  "Indexes": [
    { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`Id`" }
  ],
  "Partitioning": {
    "Method": "RANGE",
    "Expression": "Id",
    "Partitions": [
      { "Name": "p_early", "Values": "1000000" },
      { "Name": "p_rest",  "Values": "MAXVALUE" }
    ]
  }
}
```

### History partitioning (MariaDB)

`SYSTEM_TIME` partitions a system-versioned ([`IsSystemVersioned`](#mariadb-mariadbtable)) table's history: current rows live in the `CURRENT` partition, and each old version moves to a `HISTORY` partition as it is replaced. The table must declare `IsSystemVersioned: true`; [`--Validate`](validate.md) stops one that does not, or one on MySQL, which has no system versioning (`SS-PART-006`).

```jsonc
// inside the table file
"Partitioning": {
  "Method": "SYSTEM_TIME",
  "SystemTime": { "Interval": "1 MONTH", "StartsAt": "2026-01-01 00:00:00", "Auto": true }
}
```

- **`Interval` or `Limit` says when a history partition closes**: every interval, or after so many rows. Without `StartsAt` the engine starts the first interval when the table is created, and extraction writes the date it chose.
- **`Partitions` names them, or the engine does.** A list holds the `HISTORY` partitions and the one `CURRENT`. Without one, `PartitionCount` sets how many there are (`p0`, `p1`, ... and `pn`; more than two needs an `Interval` or `Limit` to rotate them), and without either the engine creates two.
- **`Auto` hands the history partitions to the engine**, which adds one whenever the last fills. The list is then the engine's, so extraction does not write it and a deploy does not compare it.

**Only the method is compared on a deployed table.** A history partition added since, by the engine or by hand, is not a difference, and the engine reports `Interval`, `StartsAt`, `Limit` and `Auto` only in `SHOW CREATE TABLE`, so they are applied when the table is created and not compared after. Changing a table to or from `SYSTEM_TIME` is repartitioning and is refused.

**What each version accepts.** MariaDB 10.3 and 10.4 accept only a list that names every partition, with no `StartsAt`; a count or `StartsAt` needs 10.5, and `Auto` needs 10.9.1. On an older server the table is created without what it cannot have, and the loss is recorded as a downgrade: without its `SYSTEM_TIME` partitioning below 10.5, and without `Auto` below 10.9.1. See the [compatibility matrix](schemaquench.md#mysql--mariadb).

---

## Partitioning (PostgreSQL)

PostgreSQL declares a partitioned table with its key and each partition as a table of its own, so `Partitioning` names the key and lists the partitions, and a partition that is partitioned again carries its own `Partitioning` one level down. SchemaSmith **creates and appends, verifies, and never moves rows**:

- A new table is created partitioned, with every declared partition. Partitions are created before any index or key, so the parent's primary key, unique keys and indexes reach every partition through the engine, as do foreign keys into the table.
- A declared partition the table lacks is added. Adding one takes an `ACCESS EXCLUSIVE` lock on the partitioned table, so under [`OnlineApply`](configuration.md) `Require` it is refused by name, and under `Prefer` it is added and recorded with mode `unavailable`.
- A key, a partition's bound, or a leaf partition's tablespace that differs from the deployed one is **refused by name before any change**, as is a declared partition that already exists as a standalone table or as a partition of another table. Changing any of them would move or re-check rows -- do it by hand, then correct the declaration.
- A new partition whose range holds rows sitting in the `DEFAULT` partition is refused by name: adding it would move them.
- A partition the package does not name is **reported and left alone**, never dropped or detached. Partition managers create partitions out of band, and a partition is data. `Partitions: []` is legal for such a table (`--Validate` warns, `SS-PART-023`).

| Property | Type | Default | Description |
|---|---|---|---|
| `Method` | string | *(required)* | `RANGE`, `LIST` or `HASH`. |
| `Expression` | string | *(required)* | The key, as it goes inside `PARTITION BY <Method> ( ... )`: a column (`"created_at"`), several (`"y, m"`), an expression (`"lower(code)"`) or a collated column. |
| `Partitions` | array | `[]` | The partitions, each in the table's schema. |

Each partition:

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | *(required)* | The partition's table name. |
| `Bound` | string | *(required)* | The whole bound clause, as `\d+` shows it: `FOR VALUES FROM (...) TO (...)`, `FOR VALUES IN (...)`, `FOR VALUES WITH (modulus n, remainder r)`, or `DEFAULT`. |
| `Tablespace` | string | `null` | Where the partition is created. A leaf already on another tablespace is refused rather than moved. A partition that is partitioned again holds no rows, so a changed tablespace is set on it, as on a partitioned table: its partitions stay where they are and new ones go there. A new partition with no `Tablespace` of its own goes where its nearest parent declares. |
| `Partitioning` | object | `null` | A partition that is itself partitioned: its key and partitions, one level down. |

```json
{
  "Name": "events",
  "Columns": [ { "Name": "region", "DataType": "text", "Nullable": false },
               { "Name": "created_at", "DataType": "timestamp with time zone", "Nullable": false },
               { "Name": "id", "DataType": "bigint", "Nullable": false } ],
  "Indexes": [ { "Name": "pk_events", "PrimaryKey": true, "Unique": true, "IndexColumns": "region,created_at,id" } ],
  "Partitioning": { "Method": "LIST", "Expression": "region", "Partitions": [
    { "Name": "events_eu", "Bound": "FOR VALUES IN ('eu')",
      "Partitioning": { "Method": "RANGE", "Expression": "created_at", "Partitions": [
        { "Name": "events_eu_old", "Bound": "FOR VALUES FROM (MINVALUE) TO ('2026-01-01 00:00:00+00')" },
        { "Name": "events_eu_2026", "Bound": "FOR VALUES FROM ('2026-01-01 00:00:00+00') TO ('2027-01-01 00:00:00+00')" } ] } },
    { "Name": "events_rest", "Bound": "DEFAULT" } ] }
}
```

**Bounds and keys compare as PostgreSQL renders them.** `0` and `'0'`, or `'2026-01-01'` and `'2026-01-01 00:00:00+00'`, are the same bound: a declaration that differs from the deployed text only in spelling is rendered by the engine on a temporary copy and matches. **A `timestamp with time zone` bound written without an offset means UTC**: SchemaSmith creates and compares partitions under the UTC time zone, whatever the connection's, and SchemaTongs writes bounds in UTC.

**What PostgreSQL does not allow on a partitioned table**, which `--Validate` reports: a primary or unique key that does not hold every key column, or one on a key with an expression in it (`SS-PART-005`); a generated column in the key (`SS-PART-021`); an unlogged partitioned table (`SS-PART-022`); and, before PostgreSQL 17, an exclusion constraint (`SS-PART-022`, a warning) or an access method (created without one, and recorded as a downgrade). A partitioned table holds no rows, so `FillFactor` and `PersistenceType` do nothing on it and are not written by SchemaTongs. Indexes, checks, statistics and comments a partition has *of its own* are not modelled: SchemaTongs names each one in a warning. Permissions on the partitioned table are not copied to partitions created later (engine behaviour).

## Scheduled Event JSON Format (MySQL / MariaDB)

Scheduled events live in the `Events/` directory of each template. That folder accepts **both** forms:

- **`.json`** — declared. The event is compared against the server, converges when it differs, and can be removed when it leaves the package.
- **`.sql`** — scripted, exactly as before: never compared with a declaration, never removed by absence. It runs again whenever its text or the event on the server has changed since it last applied, and is skipped otherwise (see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts)).

Existing packages need no change. Declaring the same event both ways is reported as `SS-EVT-001`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Event name. Required. |
| `Definition` | string | | The body after `DO`. A multi-statement body must be wrapped in `BEGIN … END` exactly as it would be in hand-written DDL. Required. |
| `ScheduleType` | string | `"EVERY"` | `"EVERY"` for a recurring event or `"AT"` for a one-shot. Read case-insensitively with surrounding spaces ignored; any other value stops the deploy rather than being guessed, since guessing would mean a one-shot event running on a schedule. |
| `Interval` | string | `null` | For `EVERY`: the interval as a value and a unit, e.g. `"1 DAY"` or `"30 MINUTE"`. Compared case- and spacing-insensitively. |
| `ExecuteAt` | string | `null` | For `AT`: when the event runs, once. |
| `Starts` | string | `null` | Optional start of the recurrence window. **Omit it and the server's own start time is left alone.** MySQL fills in an unspecified `STARTS` with the moment the event was created, so treating that as declared would make every later deploy see a difference and recreate the event — resetting its schedule each time. Set this only if you want a fixed start. SchemaTongs writes it only when the event was created with one. |
| `Ends` | string | `null` | Optional end of the recurrence window. |
| `Status` | string | `"ENABLE"` | `"ENABLE"`, `"DISABLE"` or `"DISABLE ON SLAVE"`. On MySQL 8.4 and later `DISABLE ON SLAVE` is created as `DISABLE ON REPLICA`, the spelling that release does not deprecate. Read the same way as `ScheduleType`, and any other value stops the deploy — falling back to `ENABLE` would switch on an event the package meant to leave off. |
| `Preserve` | bool | `false` | When true the event survives its last run instead of dropping itself. Matches the engine default (`NOT PRESERVE`). |
| `Description` | string | `null` | The event's `COMMENT`. An omitted value clears a comment the server has, as the engine's own DDL does. |
| `Comment` | string | `null` | **Deprecated** alias of `Description`. Still deploys; `--Validate` reports it (`SS-DESC-002`). |
| `TimeZone` | string | `null` | The time zone `Starts`, `Ends` and `ExecuteAt` are read in, as the engine stores it: an offset such as `"+05:00"`, or a named zone on a server with time-zone tables. The deploy sets it on its session around the `CREATE` and restores the session's own zone. Omitted, the event takes the deploying session's zone and the server's value is not compared. SchemaTongs writes it unless the event's zone is `SYSTEM`. |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: an event whose predicate is false on the target is left out of that deploy. See [Conditional Application](#conditional-application). |
| `SqlMode` | string | `null` | The `sql_mode` the body runs under, written as the engine reports it (`SELECT @@sql_mode` after `SET`; the engine canonicalises the list). Compared as a set of flags, so the order does not matter. The deploy sets it around the `CREATE` and restores the session's own mode. Omitted, the event takes the deploying session's mode and the server's value is not compared. SchemaTongs always writes it. |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

Removing an event from the package drops it only when `DropEventsRemovedFromProduct` is on, and only for events SchemaSmith created — one made by hand, or by a scripted `Events/` file, is never removed.

```json
{
  "Name": "nightly_purge",
  "ScheduleType": "EVERY",
  "Interval": "1 DAY",
  "Status": "ENABLE",
  "Preserve": false,
  "Definition": "DELETE FROM audit_log WHERE created_at < NOW() - INTERVAL 90 DAY"
}
```

---

## Materialized View JSON Format (PostgreSQL)

Materialized views live in the `Materialized Views/` directory of each template.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | View name. |
| `Schema` | string | `"public"` | Schema name. |
| `Definition` | string | | The complete view definition SQL. |
| `Description` | string | `null` | `COMMENT ON MATERIALIZED VIEW`. See [Descriptions](#descriptions). |
| `WithData` | bool | `true` | Whether the materialized view is populated immediately. Set to `false` for `WITH NO DATA`. |
| `Tablespace` | string | `null` | Optional tablespace. |
| `AccessMethod` | string | `null` | Storage access method. |
| `Indexes` | array | `[]` | Indexes on the materialized view, in the PostgreSQL index shape: operator classes and collations in the key, `FillFactor` written only when declared, `StorageParameters` (a change replaces the index) and `Tablespace`. |
| `ShouldApplyExpression` | string | | Conditional inclusion. |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | | Custom metadata. |

### Example

```json
{
  "Name": "active_orders",
  "Schema": "public",
  "Definition": "SELECT order_id, customer_id, order_date, total FROM public.orders WHERE status = 'active'",
  "WithData": true,
  "Indexes": [
    {
      "Name": "ux_active_orders_id",
      "Unique": true,
      "IndexColumns": "order_id"
    }
  ]
}
```

A materialized view that should be skipped for non-production environments is one `ShouldApplyExpression` away.

## Descriptions

A table, column, index (on SQL Server XML, spatial and JSON indexes included), indexed view, materialized view, sequence, enum type and domain type can carry a `Description`, and on PostgreSQL so can a foreign key, check or exclusion constraint, row-level security policy and statistics object. It is one key on every engine, stored where the engine keeps such things:

| Engine | Where `Description` lives |
|---|---|
| SQL Server | The `MS_Description` extended property, the one SSMS and most documentation tools read. On an index that backs a primary key or unique constraint it sits on the constraint. |
| PostgreSQL | `COMMENT ON TABLE` / `COLUMN` / `INDEX` / `MATERIALIZED VIEW` / `SEQUENCE` / `TYPE` / `DOMAIN` / `CONSTRAINT` / `POLICY` / `STATISTICS`. |
| MySQL, MariaDB | The `COMMENT` clause of the table, column, index, full-text index, event or (MariaDB) sequence. |

**Three states, and the engines differ on one of them.** A declared description is set, and a changed one is updated in place without rebuilding anything. `"Description": ""` removes it. An *omitted* `Description` means something different on SQL Server and PostgreSQL than on MySQL and MariaDB:

- **SQL Server and PostgreSQL:** an omitted `Description` is not managed. Whatever the database has stays, so a package that never mentions descriptions never touches the ones a DBA wrote, and a re-created indexed or materialized view keeps the comment it had.
- **MySQL and MariaDB:** the comment is part of the object's definition, so an omitted `Description` clears a comment the server has, exactly as the engine's own `CREATE TABLE` would. This is how `Comment` has always behaved there. A MariaDB sequence is the exception: its comment was not managed before 2.9, so an omitted `Description` leaves it alone, as on PostgreSQL, rather than clearing comments every existing package was written without.

**Extraction writes `Description`.** SchemaTongs reads the description back under that key on every engine. On SQL Server, `MS_Description` is the one extended property with a key of its own; every other extended property is recorded under `Extensions.ExtendedProperties` and deploys from there (below).

**Older spellings still deploy.** `Comment` on a MySQL or MariaDB table, column, index, full-text index or event, and a SQL Server `MS_Description` left inside `Extensions.ExtendedProperties` (where extraction used to put it), are read as the description when `Description` is absent. `--Validate` reports each (`SS-DESC-002`) and stops a package whose two spellings disagree (`SS-DESC-001`), since the deploy would apply `Description` and ignore the other. Re-extracting the package rewrites the old spelling.

**Extended properties (SQL Server).** Every other extended property lives in the component's `Extensions.ExtendedProperties`, keyed by name, on a table, column, index, foreign key or check constraint:

```json
{
  "Name": "[Orders]",
  "Extensions": { "ExtendedProperties": { "OwningTeam": "Billing", "Data Classification": "Confidential" } },
  "Columns": [
    { "Name": "[CardNumber]", "DataType": "VARCHAR(19)", "Nullable": true,
      "Extensions": { "ExtendedProperties": { "Data Classification": "PCI" } } }
  ]
}
```

A declared property is added, a changed value is updated in place, and `""` or `null` removes it. A name the package does not mention is left alone, as an omitted `Description` is, so a package that lists only `OwningTeam` never touches the properties a DBA added. `MS_Description` on a table, column or index is `Description` and does not belong here; a foreign key or check constraint has no `Description` key, so its `MS_Description` is set from here like any other name. The names SchemaSmith stamps for itself (`ProductName`, `PreventDrop`, `SchemaSmith_SuspendedHistory`) are never taken from a package. SchemaTongs writes every property it finds, so a re-extracted package carries what the database has. Statistics cannot carry an extended property on any version, and a check constraint on a single column is extracted as that column's `CheckExpression`, which has none.

---

## Conditional Application

Dev uses synthetic data and a lean index set. Staging mirrors production's footprint. Production carries the full reporting stack and the regulated columns. Without a declarative answer, those differences turn into per-environment file copies, branching pipelines, or hand-maintained deploy scripts -- the kind of drift that's fine until a column gets forgotten. `ShouldApplyExpression` is that declarative answer: a SQL fragment attached to a component that decides, at deployment time, whether the component should apply to the current target.

`ShouldApplyExpression` is the universal opt-in/opt-out switch on every component that supports it. How the result is read depends on where the gate sits:

- **On a table or one of its components** it is a SQL predicate, evaluated on the server: true declares the component, false leaves it out of this deploy -- and a component left out that already exists is dropped (see [A gate that turns off an existing object](schemaquench.md#a-gate-that-turns-off-an-existing-object)). A predicate that evaluates to NULL counts as true, so the component deploys. A leading `SELECT` is stripped, so write the predicate itself, not `SELECT CASE … THEN 1 ELSE 0 END`.
- **On a script folder or a data delivery** it runs as a query. A bare predicate is wrapped for you; a `SELECT` must return a number or boolean: `0`, NULL or no row is false, any other number is true, and a string such as `'false'` fails the deploy.

On a table, a component or a script folder, vary by environment by comparing against a script token each environment overrides -- here `DeployEnvironment`, declared in `Product.json` `ScriptTokens` and set per environment with `SmithySettings_ScriptTokens__DeployEnvironment`. A [custom property](custom-properties.md) is part of the package, so it reads the same everywhere and cannot tell environments apart. A data-delivery gate is the exception: it resolves only `{{SchemaName}}`, `{{ServerMajorVersion}}` and `{{CompatibilityLevel}}`, so a script token reaches the server as literal text -- gate a delivery by environment with a server-side check such as `DB_NAME() LIKE '%_dev'`.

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

Data deliveries are the one exception to "one match wins": when a table declares an array of deliveries, every one whose gate passes applies, in declared order -- see [Multiple Deliveries](#multiple-deliveries) for the pattern and the delete-overlap warning that comes with it.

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
| `enumtypes.postgresql.schema` | Enum type JSON files (PostgreSQL packages) |
| `domaintypes.postgresql.schema` | Domain type JSON files (PostgreSQL packages) |
| `events.mysql.schema` | Scheduled event JSON files (MySQL packages) |
| `events.mariadb.schema` | Scheduled event JSON files (MariaDB packages) |

Beside them, `schemasmith-release.json` names the release and the tool that last wrote the folder -- `{ "release": "2026.12.0", "tool": "SchemaTongs" }` -- rewritten each time the schemas are. It is a record for tools that read packages; no deploy reads it, and `--Validate` ignores it.

### Settings are scoped to the engines they apply to

Not every setting means something on every engine, and a generated schema reflects that in one of two ways.

**Most inapplicable settings are simply absent.** `MemoryOptimized` is a SQL Server table property, so it appears in `tables.sqlserver.schema` and in no other engine's table schema; `RowLevelSecurity` and `ExcludeConstraints` appear only in the PostgreSQL one, `Partitioning` only in the MySQL and the MariaDB ones. Of the ~70 table properties, more than 50 differ by engine. The shared `Product.json` and `Template.json` shapes are filtered the same way:

| Setting | Offered in `products.*` / `templates.*` |
|---|---|
| `DropSchemaBoundDependents` | SQL Server |
| `CdcFilegroup` (template level) | SQL Server |
| `CdcSupportsNetChanges` (template level) | SQL Server |
| `DropExcludeConstraintsRemovedFromProduct` | PostgreSQL |
| `DropStatisticsRemovedFromProduct` | SQL Server and PostgreSQL |
| `UpdateFillFactor` (template level) | SQL Server and PostgreSQL |

**In `products.*` and `templates.*`, a setting kept for more than one engine names them.** `DropStatisticsRemovedFromProduct` and template-level `UpdateFillFactor` both carry `"SQL Server and PostgreSQL only."`, in both files they appear in. Within these two shapes a note is reliable in one direction: no setting offered on every engine carries one, so a note does mean the setting is restricted. The reverse does not follow -- a restricted setting may simply have no description at all, as `ServerToQuench` does.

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
- **PostgreSQL:** `public`, `pg_catalog`, `pg_toast`, `information_schema`, plus any schema matching the `pg_temp_*` or `pg_toast_temp_*` wildcards (Postgres uses these for session-scoped temp objects).

Shared content (lookup tables, audit logs, dimension data) belongs in a regular template that runs once per database, not in a schema-template iteration. The reserved-name guard is the engine's way of catching a discovery query that accidentally returns `public` or `dbo` instead of a real tenant schema.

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

- [Custom Properties](custom-properties.md) -- The `Extensions` carrier and how to attach metadata to any component
- [Script Tokens Reference](script-tokens.md) -- Token replacement, advanced tags, automatic tokens
- [Configuration Reference](configuration.md) -- Settings files for SchemaQuench, SchemaTongs, and DataTongs
- [SchemaTongs Reference](schematongs.md) -- Extraction tool that creates schema packages
- [SchemaQuench Reference](schemaquench.md) -- Deployment tool that applies schema packages
- [Core Concepts](../guide/03-core-concepts.md) -- Conceptual overview of products, templates, and the deployment model
- [Defining Your Schema](../guide/04-defining-your-schema.md) -- Practical walkthrough of creating table JSON
