# SchemaTongs Reference

Cast your live database into version-controlled code with a single command. SchemaTongs grips every object in your database -- on **SQL Server**, **PostgreSQL**, **MySQL**, or **MariaDB** -- and extracts them into a clean schema package: tables as JSON, programmable objects as SQL scripts, everything organized and ready to commit to source control. Point it at a database, run it, and you have a deployable package that SchemaQuench can quench onto any compatible target.

The same tool, the same package format, four engines. Whatever your team runs, SchemaTongs casts it.

---

## Installation

See the [Installation guide](../guide/installation.md) for all install channels — Chocolatey, `.deb`, `.rpm`, `install.sh`, and manual download.

---

## Running SchemaTongs

An extraction installs SchemaSmith's helper procedures in the source database before it reads it, so the account needs more than read access; [Privileges](#privileges) lists the rights, and how to extract without installing anything.

From the directory containing your `SchemaTongs.settings.json`:

```bash
SchemaTongs
```

With a custom config file:

```bash
SchemaTongs --ConfigFile:C:\configs\extract-staging.json
```

With a full connection string override (platform-appropriate):

```bash
# SQL Server
SchemaTongs --ConnectionString:"Data Source=myserver;Initial Catalog=NorthwindDev;User ID=sa;Password=secret;TrustServerCertificate=True;"

# PostgreSQL
SchemaTongs --ConnectionString:"Host=myserver;Port=5432;Database=northwind;Username=tongs;Password=secret;"

# MySQL
SchemaTongs --ConnectionString:"Server=myserver;Port=3306;Database=northwind;User=tongs;Password=secret;"
```

SchemaTongs connects to the source database, reads every enabled object type, and writes the results to the configured product path. On first run it creates the full package structure; on subsequent runs it updates existing files in place and **preserves any custom metadata you have attached** under `Extensions`.

### Schema-only mode

If you just need to regenerate the `.json-schemas/*.schema` validation files for an existing product -- without connecting to a database -- use the `--WriteSchemasOnly` switch. It also adds the `$schema` reference to each package file that lacks one, which is how a package extracted before v2.7.0 gains editor validation without being re-extracted. The product path is the `Product:Path` setting, read from your `SchemaTongs.settings.json`, an environment variable or a `--Key=value` override on the command line; left blank, it is the current directory:

```bash
# Run from the directory that contains SchemaTongs.settings.json with Product:Path already set
SchemaTongs --WriteSchemasOnly

# Or set the path inline via environment variable (note the double underscore for the nested key)
SmithySettings_Product__Path=./my-product SchemaTongs --WriteSchemasOnly


# Or as a command-line override (an override needs the '=')
SchemaTongs --WriteSchemasOnly --Product__Path=./my-product
```

This reads the `Platform` from `Product.json`, regenerates the schema files on the fly from the current engine's C# domain types, and exits. No database connection, no extraction. Useful when you've updated SchemaSmith and want CI validation to match the new engine without re-extracting.

---

## Version Pre-Flight

Before any extraction work begins, SchemaTongs detects the **source** server's version, logs it, and enforces SchemaSmith's intrinsic per-engine floor. The log line is written for every run:

```
Source SqlServer version 16.0.4260.1 (compatibility level 160)
```

The compatibility level is appended on SQL Server only; the other engines have no such concept. The version string is whatever the engine itself publishes — see [SchemaQuench — The detected version is reported in each engine's own form](engine-compatibility.md#the-detected-version-is-reported-in-each-engines-own-form) for why the four differ.

**The floor is structural, not opt-in.** You declare nothing. It is the version below which the engine scripts do not run at all — SQL Server 2008, PostgreSQL 12, MySQL 5.7.16 (8.0.11 on the 8.0 line), MariaDB 10.2.13. A below-floor source aborts before extraction starts:

```
srv01: detected SqlServer version 9.00.5000.00 is below the minimum supported version
2008 (major 10). SchemaSmith cannot run against it.
```

On SQL Server the **source database's** compatibility level is checked as well and must be `100` or higher. That is reported as a distinct case, because it is a different problem with a different fix:

```
srv01: database Northwind is at compatibility level 90; SchemaSmith requires 100
(SQL Server 2008) or higher. Raise it with ALTER DATABASE ... SET COMPATIBILITY_LEVEL = 100.
```

Failing here is deliberate. Without the pre-flight, a below-floor source dies deep inside extraction with a raw engine error — on SQL Server, typically `'STRING_AGG' is not a recognized built-in function name`, which reads like a SchemaSmith bug rather than an unsupported server.

> **This is not `Product.MinimumVersion`.** That is a separate, opt-in gate you declare per product to raise the floor *further*, and it is a deployment-time concern — see [SchemaQuench — MinimumVersion pre-flight gate](engine-compatibility.md#minimumversion-pre-flight-gate). The floor described here is always enforced and cannot be lowered or disabled.

---

## Privileges

SchemaTongs reads the source through SchemaSmith's helper routines, which live in the source database ([What SchemaSmith Installs](schemaquench.md#what-schemasmith-installs-in-your-database)). What the account needs depends on whether they are already there.

**Helpers current: read access.** When a run of this SchemaSmith version has already installed the helpers in the source database, extraction only reads them. On MySQL, where the account holds `CREATE TEMPORARY TABLES`, SchemaTongs keeps a session temporary table; nothing lasting is written. The account needs read access to the objects it extracts, `EXECUTE` on SchemaSmith's routines and `SELECT` on SchemaSmith's tables there (on SQL Server, `SELECT` on the `SchemaSmith` schema, which also covers the table-valued functions the helpers use). An account that cannot read SchemaSmith's tables stops before anything is extracted, with exit code `3`:

```
SchemaSmith reads its helper routines' stamp in <database> before it uses them, and this account could not: <the engine's message> Grant this account SELECT on SchemaSmith's tables there and EXECUTE on its routines (enough when the helpers are current), or, to install or replace them, see "Installing the helpers" in the SchemaQuench reference.
```

On MySQL and MariaDB, reading the definitions of views, routines, triggers and events needs further rights; see [MySQL and MariaDB](#mysql-and-mariadb).

**Helpers missing or from another version: install rights.** Extraction installs the helpers first, and that needs the per-engine rights in [Installing the helpers](schemaquench.md#installing-the-helpers). An account without them is told what SchemaSmith was doing, the engine's own words and the grant for its engine, and the run stops with exit code `3`. Instead of granting them, you can run once as an account that has them: any deploy or extraction by it installs the helpers, and later runs need only the read access above. A read-only source is checked rather than installed into; see [Extracting from a Read-Only Replica](#extracting-from-a-read-only-replica).

Three parts of the MySQL grant need a word of explanation:

- **`PROCESS`.** The helpers extraction uses are `SQL SECURITY DEFINER` routines owned by the account that installs them, so they run with that account's rights whoever calls them. They read InnoDB's own catalog views (`INFORMATION_SCHEMA.INNODB_TABLES` and its neighbours), which MySQL shows only to an account holding `PROCESS`. The installing account needs it; an account that only calls the helpers later does not. Helpers installed by an account without it extract no table on MySQL: each one fails with `MySQL error extracting <table>: Access denied; you need (at least one of) the PROCESS privilege(s) for this operation`, and the run exits `2`. Grant `PROCESS` to the account that installed them and run again.
- **`SYSTEM_USER` (MySQL 8.0 and later).** MySQL lets only an account holding `SYSTEM_USER` replace a routine whose definer holds it. Helpers installed by such an account (`root`, for one) can therefore be replaced, when a run of another SchemaSmith version arrives, only by an account that also holds it. Either grant `SYSTEM_USER` to the account for the update, or have an account that holds it run once to replace the helpers. The second way leaves the helpers owned by that account again, so the next version's update meets the same rule; installing with the account that will keep running SchemaSmith avoids it.
- **Binary logging.** With binary logging on, the server's rule for who may create a stored function applies, on MariaDB as well: the installing account also needs `SUPER`, or the server needs `log_bin_trust_function_creators=1`.

**PostgreSQL: a table the account cannot fully read is not extracted.** `information_schema` shows a role only the columns it holds a privilege on, so a table the account holds no privilege on, or one on only some of its columns, or one in a schema it has no `USAGE` on, would be written with columns missing. It is skipped instead, with a warning that names it:

```
<schema>.<table> was not extracted: this account holds no privilege on it, or one on only some of its columns, so it cannot be read in full. Any file it has in the package is kept as it was, and the package is not up to date for it. Grant this account SELECT on the whole table (and USAGE on its schema).
```

The rest of the database extracts, and the run exits `1`. The table's owner, or a member of the owning role, needs no grant on the table, only `USAGE` on its schema. PostgreSQL shows every role its views, triggers and routines, so nothing else can be hidden there.

**MySQL and MariaDB: an object the account cannot see is named.** The catalog lists an account only the tables, views, triggers, events, routines and (MariaDB) sequences and packages it holds a privilege on. SchemaSmith's helpers list them all by name, so each one the account was not shown is named with the grant it needs, any file it has in the package is kept as it was, and the run exits `1`:

```
Table <name> was not extracted: this account holds no privilege that lets it see it. Any file it has in the package is kept as it was, and the package is not up to date for it. Grant this account SELECT on the table.
```

A view needs `SELECT` and `SHOW VIEW` on it, a trigger (named with its table) `TRIGGER` on its table, an event `EVENT` on the database, a procedure, function or package `EXECUTE` on it, and a sequence `SELECT` on it. A privilege on the database shows every routine in it, so a routine is hidden only from an account granted routines one by one. A routine the account can see but whose definition it cannot read is skipped with its own message.

**SQL Server: a login that cannot see every object is warned.** SQL Server shows a login only the objects it holds a permission on, and SchemaSmith runs nothing there with more than the login's own rights, so a hidden object cannot be named. A login that does not see every object in the database (one that is not `sysadmin`, the owner or a `db_owner` member, and holds no `VIEW DEFINITION` on the database) is told once that objects may be missing, with the grant, and the run exits `1`.

**Hidden objects and orphans.** A file whose object the account cannot see is not treated as an orphan; see [Orphan Detection](#orphan-detection).

---

## Extracting from a Read-Only Replica

SchemaTongs installs a small set of helper procedures into the database it reads from, and refreshes them whenever they are out of date. That needs write access — which the copy you most want to extract from often will not give you. A SQL Server Availability Group readable secondary, a PostgreSQL hot standby, and a MySQL/MariaDB replica are all read-only by design, and they are precisely the copies you are allowed to query hard without upsetting anyone.

Against a read-only target SchemaTongs **verifies the helpers instead of installing them**, then extracts as normal. Four outcomes:

| What it finds | What happens |
|---|---|
| Helpers present and matching this build | Extraction proceeds; nothing to report. |
| Helpers present but **older** than this build | **Warning**, then extraction proceeds. |
| Helpers present, version **not determinable** | **Warning** saying the install was skipped and they might be out of date, then extraction proceeds. |
| Helpers **absent** | **Error.** Nothing is extracted. |

> **Action required:** if extraction stops because the helpers are absent, run SchemaSmith once against the **primary** — any deploy or any extraction against a writable copy installs them — and let the change reach the replica. SchemaSmith does not attempt the install itself, because a read-only target rejects every write it needs.

A stale-helpers warning is not fatal on purpose. Refusing would make a replica useless the moment the primary is one version ahead of your CLI, which is most of the time. The warning exists because an extraction taken with older helpers can be quietly incomplete — it may not know about properties this build understands — so treat it as a reason to check the result against the primary if anything looks wrong, not as a reason to stop.

Deployment is unaffected: SchemaQuench still requires a writable target, because applying a schema genuinely cannot work without one. Use [`SkipIfReadOnly`](schema-packages.md) on a template if you want a deploy to pass over a read-only target rather than fail against it.

## Deploying an Extraction to an Older Server

A package carries what the source server reports, so a package extracted from a newer server can name things an
older one does not have. On MariaDB the common case is the collation: from 11.4 (and in Debian and Ubuntu packages
from 11.3.2) a table or column that takes the default is reported with `utf8mb4_uca1400_ai_ci`, which MariaDB before
10.10 does not know, and the deploy there fails with `1273 Unknown collation`. Replace it in the package with a
collation the older server has, such as `utf8mb4_unicode_ci`, before deploying it there. A declared sequence with a
`DataType` other than `bigint` deploys below 11.5 as a `bigint`, with a downgrade recorded; a `CREATE SEQUENCE ... AS`
in one of your own scripts fails there.

## Configuration Reference

SchemaTongs reads configuration from multiple sources, merged in precedence order (highest priority last):

1. **Settings file** -- `SchemaTongs.settings.json` in the working directory (or the file specified by `--ConfigFile`)
2. **User secrets** (debug builds only)
3. **Environment variables** with the `SmithySettings_` prefix
4. **Command-line switches** (highest precedence)

For the full explanation of configuration loading, environment variable mapping, and CLI switches, see the [Configuration Reference](configuration.md).

### Complete SchemaTongs.settings.json

```jsonc
{
  "Source": {
    "Server": "",
    "Port": "",
    "User": "",
    "Password": "",
    "IntegratedSecurity": false,       // SQL Server: Windows authentication, ignoring User/Password
    "Database": "",
    "Schema": "",                      // SQL Server / PostgreSQL: set to extract a schema template
    "Platform": "",
    "CompatEncoding": "",              // auto (blank), legacy or modern
    "CommandTimeoutSeconds": 0,        // how long one extraction command may run; 0 (default) = no limit
    "LockTimeoutSeconds": 30,          // MySQL / MariaDB: how long to wait for a table another session's DDL holds
    "ConnectionProperties": {
      "TrustServerCertificate": "True"
    }
  },
  "Product": {
    "Path": "",
    "Name": "",
    "CheckConstraintStyle": "ColumnLevel",
    "ObjectOrder": "Physical",
    "PreserveExistingOrder": true
  },
  "Template": {
    "Name": "",
    "SchemaIdentificationScript": ""   // schema templates only; blank writes a stub
  },
  "ShouldCast": {
    "Tables": true,
    "Views": true,
    "Functions": true,
    "Procedures": true,
    "TableTriggers": true,
    "ObjectList": "",
    "ValidateScripts": false,
    "SaveInvalidScripts": true,
    "ScriptDynamicDependencyRemovalForFunctions": false,   // deprecated; true only logs a warning

    "Schemas": true,

    "UserDefinedTypes": true,
    "Catalogs": true,
    "StopLists": true,
    "DDLTriggers": true,
    "XMLSchemaCollections": true,
    "IndexedViews": true,
    "Synonyms": true,
    "SecurityPolicies": true,
    "ModuleSyntax": "CreateOrAlter",

    "DomainTypes": true,
    "EnumTypes": true,
    "CompositeTypes": true,
    "Aggregates": true,
    "Sequences": true,
    "Rules": true,
    "MaterializedViews": true,
    "Collations": true,
    "Publications": true,
    "RangeTypes": true,
    "TextSearchConfigurations": true,
    "Operators": true,
    "Casts": true,
    "EventTriggers": true,

    "Events": true,
    "Packages": true,

    "ServerSettings": false,
    "DatabaseSettings": false,
    "SettingsDefaultPolicy": "Report",
    "SettingsAllowlist": "",
    "SettingsOutput": "Json",
    "ServerObjects": false
  },
  "OrphanHandling": {
    "Mode": "Detect"
  },
  "FolderMapping": {
    "Schemas": "Schemas",
    "Functions": "Functions",
    "Views": "Views",
    "Procedures": "Procedures",
    "Triggers": "Triggers"
  }
}
```

The platform-specific `ShouldCast` flags are simply ignored when they don't apply to the configured `Source:Platform`. You can leave the full set in place across all your environments. Every `ShouldCast` object flag defaults to `true` when it is left out; `ValidateScripts`, the deprecated `ScriptDynamicDependencyRemovalForFunctions` and the [settings and server-object switches](#server-and-database-settings) default to `false`. In the MySQL family, `Sequences` and `Packages` act on MariaDB only -- MySQL has neither object, so the flags mean nothing there whatever they say. `Source:CompatEncoding` takes `auto` (the default when blank), `legacy` or `modern`, choosing the payload encoding SchemaTongs uses against a SQL Server source; `auto` picks the legacy form when the database's compatibility level is below 130 or the server is older than SQL Server 2017. `Source:CommandTimeoutSeconds` is how long one extraction command may run, `0` (the default) for no limit; a command timeout set in `ConnectionProperties` or a `--ConnectionString` takes precedence. `Source:LockTimeoutSeconds` is how long extraction waits for a table another session holds, 30 seconds unless set ([A table another session holds](#a-table-another-session-holds)).

### Source connection

| Key | Type | Default | Description |
|---|---|---|---|
| `Source:Platform` | string | _(required, or its `Target:Platform` twin)_ | One of `"SqlServer"`, `"PostgreSQL"`, `"MySQL"`, or `"MariaDb"`. Determines which extraction adapter runs. |
| `Source:Server` | string | _(required, or its `Target:Server` twin)_ | Database server hostname or IP. |
| `Source:Port` | string | platform default | TCP port. SQL Server `1433`, PostgreSQL `5432`, MySQL `3306`. |
| `Source:User` | string | _(empty)_ | Login username. SQL Server allows blank for Windows authentication. |
| `Source:Password` | string | _(empty)_ | Login password. |
| `Source:Database` | string | _(required)_ | Name of the database to extract from. |
| `Source:ConnectionProperties` | object | `{}` | Arbitrary key-value pairs appended to the connection string. Platform-specific keys -- see the [Configuration Reference](configuration.md#connection-configuration). |
| `Source:CommandTimeoutSeconds` | int | `0` | How long one extraction command may run; `0` is no limit, and at most `2000000` (about 23 days). A command timeout set in `ConnectionProperties` or a `--ConnectionString` takes precedence. |
| `Source:LockTimeoutSeconds` | int | `30` | How long extraction waits for a table another session holds, 1--86400. See [A table another session holds](#a-table-another-session-holds). |

#### A table another session holds

A table another session is changing (its DDL), or has locked, cannot be read until that session lets go. SchemaTongs waits
up to `Source:LockTimeoutSeconds` for each read of it, then stops with exit code `2`, writes nothing it could not read in full, and
says which table it could not read, and why. On MySQL 5.7 and MariaDB more than one read can wait on it, so more than one wait of
`Source:LockTimeoutSeconds` can pass before it stops:

```
<database>.<table> is held by another session (its DDL, or a lock it took), so it could not be read in full while <what it was reading> (SchemaTongs waits up to 30 seconds for it, Source:LockTimeoutSeconds). Extraction stopped, and nothing it could not read in full was written. Run again once that DDL has finished, or wait longer with that setting.
```

When the table cannot be named, the message begins `A table in <database>`. Tables read in full before the stop may
already have been written; the held table's file, and every object after it, is left as it was. On MySQL 5.7 and
MariaDB a held table reads past the wait as if it were missing or had no columns; SchemaTongs checks for that rather
than write a table short of its columns. On MySQL 5.7 and MariaDB an extraction limited to listed objects ([`ObjectList`](#objectlist-filtering))
still stops when another session's DDL holds any table in the database, naming that table, once its wait has run out; more
than one wait of `Source:LockTimeoutSeconds` can pass before it stops. On MySQL 8.0 and later it extracts the listed objects.

Each connection key falls back to its `Target:` twin when the `Source:` key is absent -- `Platform`, `Server`, `Port`, `User`, `Password`, `IntegratedSecurity`, and `ConnectionProperties` -- so one settings file can point SchemaQuench and SchemaTongs at the same server.

The `--ConnectionString` switch replaces the `Source` connection settings. When provided, `Server`, `Port`, `User`, `Password` and `ConnectionProperties` are ignored. `Source:Platform` (or its `Target:Platform` twin) is still required so the right adapter can claim the connection. `Source:Database` still names the template and its `<Template>Db` token, so the two must agree: a connection string that names a different database stops the run with exit code `2`, naming both; one that names no database connects to `Source:Database`; and with no `Source:Database`, the database the connection string names is used.

### Product output

| Key | Type | Default | Description |
|---|---|---|---|
| `Product:Path` | string | `"."` | Directory where the schema package is created or updated. Blank or left out, it is the current directory. |
| `Product:Name` | string | _(directory name)_ | Product name written to `Product.json`. If blank, defaults to the last segment of `Product:Path`. |
| `Product:CheckConstraintStyle` | string | `ColumnLevel` | Controls how check constraints are written when creating a new `Product.json`. See [CheckConstraintStyle](#checkconstraintstyle). |
| `Product:ObjectOrder` | string | `Physical` | Sequence used for a table's **column list** when there is nothing to preserve. `Physical` uses the table's own column order; `Name` sorts alphabetically. Every other list is always name-ordered. See [Column and object order](#column-and-object-order). |
| `Product:PreserveExistingOrder` | bool | `true` | When a table file already exists, keep the order it already had. See [Column and object order](#column-and-object-order). |
| `Template:Name` | string | Source database name | Template name. Creates the template directory under `Templates/<Name>/`. Defaults to the `Source:Database` value when not specified. |

---

## ShouldCast Flags

Control exactly what gets cast from the database. Each object type can be individually enabled or disabled. Flags that don't apply to the active platform are simply ignored.

### All platforms

| Flag | Default | What It Extracts |
|---|---|---|
| `Tables` | `true` | Table definitions as JSON files |
| `Views` | `true` | View definitions as SQL scripts |
| `Functions` | `true` | User-defined functions |
| `Procedures` | `true` | Stored procedures |
| `TableTriggers` | `true` | Table-level triggers |
| `ObjectList` | _(empty)_ | Comma- or semicolon-separated list of specific objects to extract. See [ObjectList Filtering](#objectlist-filtering). |
| `ValidateScripts` | `false` | Parses each extracted SQL script for validity. See [Script Validation](#script-validation). |
| `SaveInvalidScripts` | `true` | When `ValidateScripts` is enabled, saves failing scripts as `.sqlerror` files. |

### SQL Server and PostgreSQL

| Flag | Default | What It Extracts |
|---|---|---|
| `Schemas` | `true` | Schema creation scripts (MySQL and MariaDB don't have schemas distinct from databases) |

### SQL Server

| Flag | Default | What It Extracts |
|---|---|---|
| `UserDefinedTypes` | `true` | User-defined data types and table types |
| `Catalogs` | `true` | Full-text catalogs |
| `StopLists` | `true` | Full-text stop lists with their stop words |
| `DDLTriggers` | `true` | Database-level DDL triggers |
| `XMLSchemaCollections` | `true` | XML schema collections |
| `IndexedViews` | `true` | Indexed (materialized) view definitions as JSON files |
| `Sequences` | `true` | Sequence objects (SQL Server 2012 and later) |
| `Synonyms` | `true` | Synonyms |
| `SecurityPolicies` | `true` | Row-level security policies (SQL Server 2016+), to `SecurityPolicies/`. See [Security policies](#security-policies-sql-server). |
| `ModuleSyntax` | `CreateOrAlter` | The statement form module scripts are written in: `CreateOrAlter` (SQL Server 2016 SP1 and later) or `Legacy` (every supported version). See [ModuleSyntax](#modulesyntax). |
| `ScriptDynamicDependencyRemovalForFunctions` | `false` | Deprecated and ignored; SchemaTongs warns when it is `true`. See [ScriptDynamicDependencyRemovalForFunctions](#scriptdynamicdependencyremovalforfunctions). |

**What the SQL Server scripts carry.** A table type is written with its identity, computed columns, defaults, a `COLLATE` that differs from the database's, its named indexes (`HASH`, `INCLUDE` and filter forms included), `IGNORE_DUP_KEY` and `MEMORY_OPTIMIZED` (2014+). A sequence keeps its type's precision, an alias type's name and an explicit `CACHE` or `NO CACHE`. A full-text catalog keeps `ACCENT_SENSITIVITY` and `AS DEFAULT`. A module renamed with `sp_rename` still carries its old name in its stored text; SchemaTongs writes it under the current name and logs a warning naming the old one, so review the body for references to it. A table trigger script ends with a `DISABLE TRIGGER` batch when the trigger is disabled and an `sp_settriggerorder` batch for each statement it is set first or last for; a database DDL trigger script ends with `DISABLE TRIGGER ... ON DATABASE` when it is disabled. Neither is part of the trigger's definition, so without the tail a redeploy would enable and unorder it. Every script whose object can carry extended properties -- schemas, modules, user-defined and table types, synonyms, XML schema collections, DDL triggers, and the partition functions and schemes in the prerequisite script -- ends with them, `MS_Description` included, each added or updated by name, so a deploy to a database that never had them carries them.

**Created once, not converged.** Schemas, user-defined and table types, synonyms, full-text catalogs and stop lists, and XML schema collections are written as a `CREATE` inside an existence check (`IF NOT EXISTS (...)`). SQL Server cannot alter most of them in place, and a type cannot be dropped while a column or parameter uses it, so the script never replaces what is there. A redeploy is therefore safe, and an edited script changes nothing once the object exists. To change one, write the change as a [migration script](schemaquench.md#migration-script-tracking): an `ALTER` where SQL Server has one (`ALTER XML SCHEMA COLLECTION ... ADD`, `ALTER FULLTEXT CATALOG`), otherwise a drop and re-create in an order its dependents allow. Module scripts (views, functions, procedures, triggers) are different: they are written as `CREATE OR ALTER` (or the `Legacy` stub and `ALTER`), so an edit deploys.

**A sequence is written as declared JSON** in `Sequences/` (SQL Server 2012 and later), its current value never, so the deploy converges each attribute `ALTER SEQUENCE` can change and never resets it (see [Sequence JSON Format](declared-objects.md#sequence-json-format-postgresql-sql-server-mariadb)). A re-extraction that writes `X.json` beside the `X.sql` an earlier version wrote treats the script as superseded, not orphaned: it is reported, deleted under `DetectDeleteAndCleanup`, and never dropped by a cleanup script.

### PostgreSQL

| Flag | Default | What It Extracts |
|---|---|---|
| `DomainTypes` | `true` | Domain types (`CREATE DOMAIN`) as JSON files |
| `EnumTypes` | `true` | Enum types (`CREATE TYPE ... AS ENUM`) as JSON files |
| `CompositeTypes` | `true` | `CREATE TYPE ... AS (...)` composite types |
| `Aggregates` | `true` | User-defined aggregate functions |
| `Sequences` | `true` | Sequence objects as JSON files |
| `Rules` | `true` | Rules attached to tables and views |
| `MaterializedViews` | `true` | Materialized view definitions as JSON files |
| `Collations` | `true` | `CREATE COLLATION` objects |
| `Publications` | `true` | Logical-replication publications |
| `RangeTypes` | `true` | `CREATE TYPE ... AS RANGE` types, to `Range Types/` |
| `TextSearchConfigurations` | `true` | Text search configurations and the dictionaries they map to, to `Text Search Configurations/` |
| `Operators` | `true` | User-defined operators, to `Operators/` |
| `Casts` | `true` | User-defined casts, to `Casts/` |
| `EventTriggers` | `true` | Event triggers, to `Event Triggers/` |

The last five folders are added to `Template.json` the first time something is extracted into them, so a package with none of them stays loadable by releases before 2.8.

**What the PostgreSQL scripts carry.** A trigger script is `DROP TRIGGER IF EXISTS` followed by the engine's own definition (`pg_get_triggerdef`), with an `ALTER TABLE ... DISABLE TRIGGER`, `ENABLE REPLICA TRIGGER` or `ENABLE ALWAYS TRIGGER` line when the trigger is in that state, so it deploys on every version from 12 and a constraint trigger deploys again. A view is `CREATE OR REPLACE VIEW` with its options (`security_barrier`, `security_invoker`, `check_option`) in the `WITH` clause. An aggregate is written in the shape `pg_dump` uses, with every support function schema-qualified and the initial condition quoted. Composite-type attributes are quoted and carry a `COLLATE` that differs from the type's default. Collations and publications are written from the columns the server version has: a collation's locale and provider, as `PROVIDER = icu` (with `RULES` on 16+) or `PROVIDER = builtin` (17+), or for `libc` as `LC_COLLATE` and `LC_CTYPE` with no `PROVIDER` clause; a publication's `publish_via_partition_root` (13+), row filter, column list and `TABLES IN SCHEMA` (15+), and `publish_generated_columns` (18+). A package extracted from a newer server deploys to an older one only where those clauses exist there. A publication script creates the publication if it is missing and then sets its tables and options with `ALTER PUBLICATION ... SET`, so editing the script changes a publication that already exists: a table added to its list is published, and one removed stops being published. A `FOR ALL TABLES` publication keeps that form, which `ALTER` cannot change, and a publication left with no tables keeps the ones it has. A script extracted before 2.8 creates only; extract again to get the converging form. An object with a comment ends with its `COMMENT ON` statement -- schemas, functions, procedures, aggregates, views, triggers, rules, composite and range types, collations, publications, text search configurations, operators, casts and event triggers -- so a deploy to a database that never had it carries it.

**Range types, text search configurations, operators, casts and event triggers.** Each is written in the shape `pg_dump` uses:

- **Range type** -- the subtype, an operator class or collation only where it differs from the subtype's default, the `CANONICAL` and `SUBTYPE_DIFF` functions, and on 14+ a multirange type name the engine would not have chosen. The functions and multirange casts the engine creates with a range type are not extracted; they come back with it.
- **Text search configuration** -- its parser and every token-to-dictionaries mapping. Any dictionary it maps to outside `pg_catalog` is created in the same script. A re-run replaces every mapping, so a mapping changed by hand is put back.
- **Operator** -- one file per signature, named `schema.op(left, right).sql` with `NONE` for a missing side (a character a Windows file name cannot hold, and `%` itself, is written as `%` and its hex code, so `<->` becomes `%3C-%3E`), with its function, argument types, commutator, negator, estimators and `HASHES` / `MERGES`.
- **Cast** -- named by its two types (`app.cents AS integer.sql`), `WITH FUNCTION`, `WITH INOUT` or `WITHOUT FUNCTION`, and `AS ASSIGNMENT` or `AS IMPLICIT`.
- **Event trigger** -- `DROP EVENT TRIGGER IF EXISTS` and its definition with the `WHEN TAG IN` list, then its enabled state. `Event Triggers/` is the last folder of the `AfterTablesObjects` slot. Creating an event trigger needs a superuser.

Range types, operators and casts are created where they are missing and left alone where they exist, like a composite type: PostgreSQL cannot alter a range type or a cast, and an operator only in part. To change one, write the change as a [migration script](schemaquench.md#migration-script-tracking). A text search configuration's parser is likewise create-time. Operators and casts write no line in an orphan cleanup script, because their file names cannot be read back into the signature a `DROP` needs; the orphan is still reported.

### MySQL and MariaDB

| Flag | Default | What It Extracts |
|---|---|---|
| `Events` | `true` | Scheduled events |
| `Packages` | `true` | MariaDB packages (10.3+) and their bodies, to `Packages/` |
| `Sequences` | `true` | MariaDB sequences (10.3+), as declared JSON in `Sequences/` |

**Views, functions, procedures and triggers are written from the engine's own DDL** (`SHOW CREATE`), so everything the server knows about the object comes with it: parameter modes and character sets, defaults, `AGGREGATE` and `RETURNS ROW` functions, multi-event and `UPDATE OF` triggers, `COMMENT`, `SQL SECURITY`, a view's `ALGORITHM` and `CHECK OPTION`, and MySQL 9.4's JSON duality views. The `DEFINER` clause is removed, so a deployed object's definer is the account that deploys it. Two things are added to what the server returns:

- **A routine or trigger script sets the object's own `sql_mode` around its `CREATE`** and restores the session's mode afterwards. The server renders the text in that mode (double-quoted identifiers under `ANSI_QUOTES`, Oracle syntax under `ORACLE`) and runs the body under it, so the deployed object keeps it whatever mode the target server runs.
- **A trigger's `FOLLOWS` is rebuilt from the catalog's `ACTION_ORDER`.** `SHOW CREATE TRIGGER` returns the statement as it was written, which never carries the order. A follower whose file sorts before its predecessor fails on the deploy's first pass and is created on the retry pass.
- **A MariaDB package and its body are one file in `Packages/`**: `DROP PACKAGE IF EXISTS`, then each half under the `sql_mode` it was created in (`ORACLE`, or from 11.4 any mode), so a redeploy replaces both. A package with no body is written without one. The folder is added to `Template.json` the first time a package is extracted.
- **A MariaDB sequence is written as declared JSON in `Sequences/`**, its options read from `SHOW CREATE SEQUENCE` and its current value never, so the deploy converges each attribute in place and never resets it (see [Sequence JSON Format](declared-objects.md#sequence-json-format-postgresql-sql-server-mariadb)). A column default of `nextval(`db`.`s`)` is written with the bare sequence name, so the package deploys to any database.

A view is written as `CREATE OR REPLACE VIEW`, so a view that fails to deploy leaves the previous view in place. A reference to a table in the same database is written unqualified, and a reference to another database keeps its qualifier, so the package deploys to a database of any name.

**Extraction privileges.** The account needs `SELECT` on the database, `SHOW VIEW` for views, `TRIGGER` for triggers, `EVENT` for events, and, for the body of a routine it did not create, global `SELECT` (MySQL 8.0.20+: `SHOW_ROUTINE`; MariaDB: `SELECT` on `mysql.proc`). An object whose definition the server will not return is logged as skipped and counted in the run's skipped objects; without the `TRIGGER` privilege the catalog lists no triggers at all, and SchemaTongs says so once.

---

## Server and Database Settings

SchemaTongs can capture how a reference server is configured, so a package brings every server of its class into line -- or reports how each one differs -- with the differences visible in source control. It writes the [settings files SchemaQuench reads](schema-packages.md#server-and-database-settings), and on SQL Server it can also script the server's own objects: Agent jobs, audits, server triggers and Extended Events sessions. Every switch is off by default, so an extraction without them reads nothing new and writes nothing new.

| Switch | Default | What it writes |
|---|---|---|
| `ShouldCast:ServerSettings` | `false` | `ServerSettings.json` beside `Product.json` |
| `ShouldCast:DatabaseSettings` | `false` | `DatabaseSettings.json` in the template folder. Skipped, with a warning, for a [schema template](#schema-only-mode): a database setting runs once per database. |
| `ShouldCast:SettingsDefaultPolicy` | `Report` | The `Fix` and `OnDrift` written on every setting: `Report` (`false`, `Warn`), `EnforceWarn` (`true`, `Warn`) or `EnforceError` (`true`, `Error`). Edit any of them afterwards. |
| `ShouldCast:SettingsAllowlist` | _(empty)_ | A file naming exactly the settings to capture (format below). |
| `ShouldCast:SettingsOutput` | `Json` | `Json`, `Script` or `Both` (below). |
| `ShouldCast:ServerObjects` | `false` | SQL Server's server-level objects, as product `After` folders (below). |

**What gets captured.** Without an allowlist, only settings that differ from what the engine starts with, and none that names this machine -- a file path, the host, the port, a server id, or a size the server picks from the machine's memory and CPUs when nothing sets it. What counts as the default:

- **SQL Server:** a configuration option that differs from its documented default (an option outside that list is captured only when allowlisted), each trace flag that is on globally, a database option that differs from the `model` database, and a database-scoped configuration that is not at its default.
- **PostgreSQL:** a server parameter whose value in the configuration files (where `ALTER SYSTEM` writes) or on the command line differs from the built-in one -- so the values `initdb` writes at their defaults are left out, and a change waiting for a restart is captured at its new value, if the login can read `pg_file_settings` (by default only a superuser can) -- and every setting the database carries itself. The locale and time-zone parameters `initdb` takes from the machine count as machine-specific.
- **MySQL 8.0 and later:** a variable whose value did not come from the build. A persisted variable is captured at its persisted value, also before the restart that applies it. A variable a session can also set counts only when it was persisted or set in an option file or on the command line, because MySQL reports a session's own `SET` as a runtime change. **MariaDB:** a variable set in an option file, on the command line or with `SET GLOBAL` that differs from its default; a value the build derives or the server sizes itself is left out. **`character_set_server` and `collation_server`**, on both engines: neither server says that an option file or the command line set them, so they are captured when they differ from what that version is built with, and left out when set to just that. A stock MariaDB 10.6 or 11.4 container shows both, because its image has an option file that sets `utf8mb4` and those versions are built with `latin1`. On a version whose build SchemaTongs does not know, it leaves the two out, with a warning. **MySQL 5.7** cannot say which variables were changed, so it captures server variables only from an allowlist, and SchemaTongs says so. On either engine, a database's character set and collation are captured when they differ from the server's. **MariaDB 13.0 to 13.1:** a captured `old_mode` that holds `UTF8_IS_UTF8MB3`, part of 13.0's default, brings 13.0's meaning of `utf8` to a 13.1 server until it restarts; 13.1 left it out of the default, so there `utf8` in SQL text means `utf8mb4`. Take the flag out of the captured value unless you want the old meaning.

**Allowlists are exact.** An allowlist captures exactly its settings, at their default or not, machine-specific or not. An allowlisted setting the server does not have is warned about. A scope the file leaves out captures nothing.

```json
{
  "Server":   [ { "Kind": "Configuration", "Name": "max server memory (MB)" } ],
  "Database": [ { "Kind": "Option", "Name": "COMPATIBILITY_LEVEL" } ]
}
```

**Three output forms.** `Json` writes the settings files. `Script` writes one compare-then-set script per setting instead -- into a `ServerSettings` folder registered as a product `Before` folder, or a `DatabaseSettings` folder registered as the template's `Setup` folder -- for a team that would rather review SQL. `Both` writes the JSON, which deploys, and the scripts into `ServerSettingsScripts` / `DatabaseSettingsScripts`, which no slot runs, as a copy to read; nothing is applied twice.

A value that no supported version of the engine takes -- outside the setting's range, or not one of its words, by the engine's own catalog -- is not scripted: the extraction warns `<setting> is not scripted: <reason>` and goes on, rather than writing a script that every deploy would run against a server that refuses the value (MySQL and MariaDB hold the nearest number in range instead, with a warning). `--Validate` warns of the same values in a settings file (`SS-SET-005`).

### Server objects (SQL Server)

With `ShouldCast:ServerObjects`, each of the server's own objects is written as one script that is safe to run on every deploy, into product `After` folders that run on every server the product deploys to -- each instance carries its own. The folders are added to `Product.json` in the order the objects depend on each other:

| Folder | Holds |
|---|---|
| `ServerTriggers` | Server DDL and logon triggers, with their enabled state |
| `AgentOperators` | SQL Server Agent operators |
| `AgentJobs` | Agent jobs, with their steps and schedules |
| `AgentAlerts` | Agent alerts and the operators they notify |
| `ServerAudits` | Server audits (to a file, the security log or the application log), then their specifications |
| `EventSessions` | Extended Events sessions, except the ones SQL Server ships with |

- **Jobs update in place.** A job's `job_id`, and with it the job's history, stays attached. A job that is running when the deploy reaches it is left as it is, and the run says so; the next deploy brings it into line.
- **Unchanged, untouched.** A job, audit, specification or session script changes the object only when the target's differs from it. A running session is not restarted; an audit is not switched off and on.
- **Edit a job in the package.** A job script declares the job's settings, its steps and its schedules as values at the top, and compares the server's job with them. Edit a value -- a step's command, a schedule's time -- and the next deploy applies it, keeping the job's id and history, and the deploy after that leaves it alone. Audit, specification and session scripts carry a fingerprint of the object as captured instead, so an edit to one of those does not reach a server that still matches it: change the object on the reference server and extract again, as each script's header says.
- **No credentials.** Linked servers, credentials, proxies and Database Mail accounts are left out. A job step that runs under a proxy is written without it, with a warning.
- **No drop by absence.** An object removed from the package stays on the server, as with every scripted object.

An audit's file path is written as the source has it, so servers of one class should share their audit paths.


## Folder Mapping

By default, each extracted object type lands in the standard folder for the active platform (see [Schema Packages -- Default Folders](schema-packages.md#default-folders)). The optional `FolderMapping` section lets you rename those default folders without breaking SchemaQuench's recognition of them.

```json
{
  "FolderMapping": {
    "Schemas": "01_Schemas",
    "Functions": "02_Functions",
    "Views": "03_Views",
    "Procedures": "04_Procedures",
    "Triggers": "05_Triggers"
  }
}
```

The keys are `ScriptObjectType` values (e.g., `Schemas`, `Functions`, `Views`, `Procedures`, `Triggers`, `DomainTypes`, `EnumTypes`, `CompositeTypes`, `Sequences`, `Rules`, `Aggregates`, `Events`, etc.). The values are the folder names you want to use under each template directory.

A few rules:

- **Fixed folders cannot be remapped.** `IndexedViews` (SQL Server) and `MaterializedViews` (PostgreSQL) always live in `Indexed Views/` and `Materialized Views/`. Tables always live in `Tables/`.
- **Duplicate folder names are rejected.** SchemaTongs validates the mapping before it writes anything: an unknown object type, a fixed folder, or two object types mapped to the same folder stops the run with exit code `2`, and no `Product.json`, `Template.json` or folder is created, so the corrected rerun starts clean.
- **Unmapped types use the platform default.** Anything you leave out of `FolderMapping` keeps its standard folder name.
- **An existing template keeps its folders.** The mapping shapes a template SchemaTongs creates. Once `Template.json` exists, its `ScriptFolders` decide where each type goes, and a mapping that names a different folder draws a warning; edit `Template.json` (and move the folder) to rename one later.

This pairs naturally with the `ScriptFolders` array on `Template.json`. You can extract using your renamed folder layout and SchemaQuench will still pick up the right slot for each folder.

---

## ObjectList Filtering

The `ObjectList` setting restricts extraction to a specific set of objects. Provide a comma- or semicolon-separated list of object names:

```json
{
  "ShouldCast": {
    "ObjectList": "dbo.Customer,dbo.vw_ActiveCustomers,usp_GetOrders"
  }
}
```

Names can be specified with or without a schema prefix. Matching is case-insensitive. On PostgreSQL a routine can also be named by its argument types, `public.add_tax(numeric, text)`, which picks one overload, and a trigger by its own name. When `ObjectList` is empty (the default), all objects matching the enabled `ShouldCast` flags are extracted.

When `ObjectList` is active, **orphan detection is automatically disabled** -- SchemaTongs can't tell which files are genuinely orphaned when only a subset of objects is being extracted.

---

## Orphan Detection

Databases change. Objects get dropped or renamed. The old script files linger in your package -- unless you tell SchemaTongs what to do about them. Configure orphan behavior with `OrphanHandling:Mode`:

| Mode | Behavior |
|---|---|
| `Detect` | Orphaned files are logged as warnings. No files are modified or deleted. **Default.** |
| `DetectWithCleanupScripts` | Orphaned files are logged. For each orphan in a script folder, a cleanup script containing a `DROP` statement is generated as `_OrphanCleanup_<FolderName>.sql` in the template's `Logs` folder (`Templates/<Name>/Logs/`), with any spaces in the folder name removed (`_OrphanCleanup_TextSearchConfigurations.sql`). An orphaned schema, operator or cast gets no `DROP` line -- a schema is never dropped this way, and an operator's or cast's file name cannot be read back into the signature a `DROP` needs -- but it is still reported. The orphaned files themselves are left in place. |
| `DetectDeleteAndCleanup` | Orphaned files are deleted from the package. Cleanup `DROP` scripts are generated in the template's `Logs` folder, as above. |

### When to use each mode

- **`Detect`** -- Safe default. Use during routine re-extraction when you want to review orphans manually before taking action.
- **`DetectWithCleanupScripts`** -- Use when you want SchemaTongs to prepare the cleanup work but you want to review the generated scripts and delete orphaned files yourself.
- **`DetectDeleteAndCleanup`** -- Use when you trust the extraction to be authoritative and want a fully clean package after each run. Particularly useful in automated pipelines.

### How it works

SchemaTongs builds a file index for each extraction folder before extraction begins. As objects are extracted and written to disk, each file is marked as "written." After extraction completes, any indexed file that wasn't written is an orphan. Cleanup scripts a previous run left in the template's `Logs` folder are moved into a subfolder of it named for the time of the move (`yyyy-MM-dd_HHmmss`) before new ones are generated.

Orphan detection only runs for object types that were fully extracted (`ShouldCast` flag enabled and no `ObjectList` filter active).

Two kinds of file are never orphans, because extraction was never going to write them:

- **Files in the SchemaSmith namespace** -- `SchemaSmith.<name>` on SQL Server and PostgreSQL, `SchemaSmith_<name>` on MySQL and MariaDB. Extraction does not read that namespace (see [Excluded Objects](#excluded-objects)), but your own objects can live there: the [recycle-bin hooks](recyclebin.md) do.
- **Gated table declarations** -- a table file with a `ShouldApplyExpression` whose table is absent from this source. The gate kept it off this database; it was not removed.

**Not written is not the same as gone.** Before a file counts as an orphan, SchemaTongs checks that its object is no longer in the database. A file whose object is still there but whose definition this account cannot see, or whose absence the account cannot confirm, is kept in every mode: it is not deleted and gets no cleanup line. A warning names it (`Kept <file> in <folder>: its object is still in the database, but this account cannot see its definition, so it was not extracted.`, or `... this account could not confirm whether it is still in the database (<reason>).`), and it is counted as a skipped object, so the run exits `1`. Give the account visibility of the object (`VIEW DEFINITION` on SQL Server) and extract again, or remove the file by hand if the object is gone. A file whose object the run found but failed to extract (an extraction error, or on PostgreSQL a table the account can see but cannot read in full) is kept the same way, after the warning that named the failure, and listed once per folder: `Retained <n> file(s) in <folder> for objects this run could not extract; they are still in the database and are not treated as removed: <files>`. `Kept` means the object could not be seen or its absence confirmed; `Retained` means it was seen and its extraction failed.

The object of a schema template's file is looked for in the schema the template is extracted from (`Source:Schema`), and a cleanup script's `DROP` names that schema.

**A source with nothing in it removes nothing.** An extraction that finds no object at all, while the package holds files for the kinds it extracted, most often read the wrong database. Every file is kept, no `DROP` is written, a warning names the database (`This extraction found no object in database <name>, while the package holds <n> file(s) for objects of these kinds.`), and the run exits `1`. In `Detect` the warning is printed and the exit code does not change. If the database really was emptied, remove the files by hand.

### The core tension

An "orphan" might be a script for an object that was genuinely removed from the database, OR it might be a new object you added to the package that has not been deployed yet. Deleting it automatically would destroy your pending work. The default (`Detect`) is conservative because it never destroys anything -- it just tells you.

---

## Custom Property Preservation

Custom metadata you've attached to your tables under [`Extensions`](custom-properties.md) is preserved across re-extractions. When SchemaTongs writes a table file, it checks whether a previous file existed for the same table and copies the previous `Extensions` content forward onto the freshly extracted table.

One entry is not carried: a SQL Server `MS_Description` left inside `ExtendedProperties` by an older extraction. That value is `Description` now, read fresh from the database on every extraction, so the stale copy is dropped rather than left to disagree with it (see [Descriptions](table-json.md#descriptions)).

The preservation pass uses the component's `Name` (with quote/bracket characters stripped, case-insensitive). For columns and the table itself, matching also falls back to `OldName`, so renamed components keep their custom metadata as long as you set `OldName` correctly before the rename is deployed.

| Component | Matched By | All Platforms |
|---|---|---|
| Table | root object | Yes |
| Column | `Name`, then `OldName` | Yes |
| Index | `Name` | Yes |
| ForeignKey | `Name` | Yes |
| CheckConstraint | `Name` | Yes |
| ExcludeConstraint | `Name` | PostgreSQL only |
| Statistic | `Name` | SQL Server, PostgreSQL |
| FullTextIndex | `Name` | SQL Server, MySQL, MariaDB |
| MaterializedView | root object | PostgreSQL only |
| IndexedView | root object | SQL Server only |
| XmlIndex | `Name` | SQL Server only |
| SpatialIndex | `Name` | SQL Server only |
| JsonIndex | `Name` | SQL Server only |

This is what makes [Custom Properties](custom-properties.md) trustworthy across the SchemaTongs / SchemaQuench round-trip: you attach metadata once, and it survives every re-extraction as long as the underlying object stays.

Only keys under `Extensions` are yours to add. Before it writes anything, an extraction into an existing package reads `Product.json`, the template's `Template.json` and, when it extracts tables, every table file in the `Tables` folder and the folders under it, as a deploy reads them; it reads them all even when `ObjectList` names only some tables, since a deploy reads them all. A key the deploy would refuse, such as a misspelt `ScriptTokns` or an `Owner` added outside `Extensions`, or a table file that cannot be read at all, stops the run before any file is written, and the stop names every such file and key with its path and position, so you can correct them all in one pass (`--Validate` reports the same keys). Correct a misspelt key, move one you keep for your own use under `Extensions`, or remove it, and run again; a table file that cannot be read can also be deleted, to have its table extracted fresh.

---

## Table File Naming

SchemaTongs writes each table file under a canonical name derived from the table's content:

```
<schema>.<table>[.<VariantName>].json
```

The optional `VariantName` segment comes after the schema and table, so a table's [conditional variants](schema-packages.md#conditional-application) sort together in source control and in a file listing. The schema segment is omitted whenever the table's content carries no `Schema` (`<table>[.<VariantName>].json`): MySQL and MariaDB, which have no per-table schema; schema-template packages, where the schema is the iteration variable; and PostgreSQL tables in the default `public` schema, which SchemaTongs omits from the written content so the deploy re-resolves it. A PostgreSQL table in a *named* schema keeps both the content `Schema` and the filename prefix (`sales.order_lines.json`). In a schema template the variant follows a `~` instead of a dot (`<table>[~<VariantName>].json`, as in `Customers~eu.json`), because a schema template refuses a dot in a table's file name.

A table's identity lives in its file *content* -- `Schema`, `Name`, and `VariantName` -- not in its filename. SchemaTongs matches an existing file to an extracted table by that content identity, so a file you renamed by hand is still found and refreshed in place rather than duplicated. On PostgreSQL, `"Schema": "public"` and an absent `Schema` are the same identity: extraction omits the default schema, and a file that declares it is refreshed in place and keeps declaring it. The canonical name is a convention, not a contract: if a file's name drifts from canonical, the deploy still works and [`--Validate`](validate.md#file-naming) emits an `SS-FILE-NAME-003` warning pointing at the canonical name.

**Case in a table name.** A file named for its table in another case (`Widget.json` for `widget`) is renamed to the table's own spelling, since Windows and macOS would otherwise keep the old name. Two tables whose names, or whose schemas' names, differ only in case cannot both have a file -- on Windows and macOS the two files cannot exist side by side -- so extraction stops before writing anything and names them: rename one of each pair, or leave the pair out by listing the other objects in `ObjectList`, which ignores case. A table is refused, not given another file name, because other files are named after it: its data file takes the table's name, and in a schema template a `~` in a table's file name marks a variant. Nothing is named after any other object's file, so on such a system the second of two views, routines, types, sequences or other objects whose names differ only in case gets a suffix: `public.Orders.sql` and `public.orders~2.sql`. A later extraction into the same package keeps each object in the file it has. On a MySQL or MariaDB server with lower_case_table_names set to 1, the default on Windows, the server keeps every table name in lowercase, so that is the table's own spelling: a package file named `Orders.json` is renamed to `orders.json`, and the table's `Name` is written in lowercase.

**A dot in a schema or table name.** Table `b.c` in schema `a` and table `c` in schema `a.b` both come to `a.b.c.json`. The second one extracted gets a number, `a.b.c~2.json`, and a later extraction into the same package keeps each table in the file it has. Scripts are numbered in the same way. `--Validate` accepts the number.

**Case in a folder name.** On Linux `tables/` and `Tables/` are two folders. An extraction into a package that spells a folder in another case than the one it writes stops before writing anything, exit code `2`, and lists what to rename: it would otherwise write every object a second time beside the first. `Template:Name` counts too, so `main` is refused where `Templates/Main` exists. On Windows and macOS the two are one folder, and nothing is refused.

## Routine File Naming (PostgreSQL)

A PostgreSQL function, procedure or aggregate is written as `<schema>.<name>.sql`. When a name is **overloaded**, each
signature gets its own file named by its argument types -- `public.f_over(integer).sql`, `public.f_over(text).sql` --
so every overload deploys; a name with one signature keeps the plain file name, and nothing in an existing package
changes until a second signature appears. On that re-extraction the plain file the single signature had is replaced by
the suffixed one (the log says `Renamed public.f_over.sql to public.f_over(integer).sql`); it is not reported as an
orphan.


## Variant Reconciliation on Re-Extraction

When a table -- or one of its components (column, index, foreign key, constraint, statistic, full-text index) -- carries an authored [variant set](schema-packages.md#conditional-application) (two or more same-named entries each gated by `ShouldApplyExpression`), SchemaTongs can only ever see one physical shape on the source database. Rather than discard what it extracted, it **evaluates each variant's gate against the source and folds the extracted shape into the variant that is active there**, keeping that variant's gate and `VariantName` and leaving the inactive variants untouched. Real drift on the deployed variant is captured, not lost.

If no single variant's gate is active on the source, the extracted shape is written as an **ungated** entry alongside the authored variants; `--Validate` then flags the ungated-plus-gated mix (`SS-DUP-001`) so you can fold it into the right variant or gate it. A malformed or erroring gate fails the extraction rather than guessing (fail-closed).

---

## Script Validation

Catch problems at extraction time instead of discovering them during deployment. When `ShouldCast:ValidateScripts` is `true`, SchemaTongs tests each extracted SQL script for validity immediately after writing it. Views, functions and procedures (and, on PostgreSQL, window functions and aggregates) are compiled server-side under a temporary name -- except SQL Server's schema-bound views and functions, which are not validated -- and the work is undone, so nothing on the source changes: SQL Server and PostgreSQL roll the transaction back, and MySQL and MariaDB drop the temporary object (below). SQL Server table triggers and DDL triggers are checked with `SET PARSEONLY`. PostgreSQL triggers, trigger functions and rules, MySQL and MariaDB triggers, and every other object type are not validated.

On MySQL and MariaDB there is no rollback for DDL, so a view, function or procedure is validated by creating it under a temporary name (`_validate_` followed by twelve hex characters) on the source database and dropping it straight after, under the object's own `sql_mode`. Triggers are not validated on these engines: `CREATE TRIGGER` cannot be parsed without being created, and a temporary trigger would be live on the source table while it was checked.

### Invalid script handling

Scripts that fail validation are handled according to `ShouldCast:SaveInvalidScripts`:

| SaveInvalidScripts | Behavior |
|---|---|
| `true` (default) | The script is saved with a `.sqlerror` extension instead of `.sql`. The original `.sql` file (if any) is removed. |
| `false` | The script isn't written to disk at all. |

### .sqlerror files

`.sqlerror` files are SQL scripts that failed extraction validation. They serve as a record of potential problems without blocking the rest of the package.

| Tool | Behavior |
|---|---|
| **SchemaQuench** | Skips `.sqlerror` files -- only `.sql` files are loaded and executed. |
| **SchemaTongs** | On re-extraction, overwrites `.sqlerror` files with the latest content. If the script still fails validation, it stays as `.sqlerror`. If it now passes, it's written as `.sql` and the `.sqlerror` is removed. |

### False positives

Validation failures aren't always genuine errors. Common false positives include:

- **Cross-database references** -- Scripts referencing objects in another database may fail when the parser can't resolve the cross-database context.
- **Temporary objects** -- References to temp tables or variables created elsewhere in the same batch.
- **Forward references inside the same batch** -- A function that calls another function created later in the same script.

To override a false positive, rename the file from `.sqlerror` to `.sql`. SchemaQuench will then include it in the next deployment.

When any scripts fail validation, SchemaTongs writes an `_InvalidObjectCleanup.sql` file in the template's `Logs` folder (`Templates/<Name>/Logs/`). It holds a count of the invalid objects the run found and a `DROP` statement for each one a `DROP` can be written for. Review it before running any of it: a false positive is listed there too. A file a previous run left is moved into a subfolder named for the time of the move (`yyyy-MM-dd_HHmmss`).

### Exit code

Extraction carries on past an object it cannot write, and the exit code tells a pipeline whether the package is complete:

| Code | Meaning |
|---|---|
| `0` | Every object was extracted. |
| `1` | Finished, but the package is missing something: a script failed validation (saved as `.sqlerror` or removed), an existing `.sqlerror` was skipped with validation off, a module is encrypted (SQL Server), an index is of a kind a package cannot declare yet (SQL Server vector indexes), a table is a FileTable or an external table, a PostgreSQL table inherits from another or is a typed table, a PostgreSQL partitioned table has a partition in another schema or a foreign-table partition, a PostgreSQL base type, operator class or family, or text search parser or template needs a server library, a procedure is numbered, a MySQL routine is written in a language other than SQL, a MariaDB server before 10.2.22 has a CHECK constraint, which it gives no way to read, the server did not return a MySQL or MariaDB object's definition, or an object's definition came back empty. The summary counts them under `Skipped` and `Invalid`. |
| `2` | At least one table failed to extract. |

The full table of codes is in [Configuration -- Exit Codes](configuration.md#exit-codes).

---

## Subfolder Preservation

Organize your scripts however makes sense for your team -- SchemaTongs respects that structure across re-extractions. Any extracted script folder supports user-created subfolders for organizing scripts. For example, you might organize stored procedures by domain:

```
Procedures/
  Orders/
    public.usp_get_order.sql
    public.usp_create_order.sql
  Customers/
    public.usp_get_customer.sql
```

SchemaTongs preserves these subfolders across re-extraction. Before extraction begins, it builds a file index that maps every `.sql`, `.sqlerror`, and `.json` file to its full path, including any subfolder. When writing an extracted object, SchemaTongs checks the index:

- If the file already exists in a subfolder, it's written back to that same subfolder.
- If the file exists in multiple subfolders, a warning is logged and the file is written to the folder root.
- If the file is new (not in the index), it's written to the folder root.

New objects always appear in the root of their folder. Move them into subfolders as desired -- SchemaTongs will remember the location on the next run. This means you can shape your extracted package to fit *your* code review and team conventions, not the other way around.

---

## Prerequisite Scripts (SQL Server)

Some objects a package depends on are not modelled, so SchemaTongs writes them as generated scripts in the template's `Prerequisites/` folder, which deploys before the tables. There are two:

- `AlwaysEncryptedKeys.sql`: every column master key and column encryption key in the source database. Each key is created only where it is missing, and the script skips itself with a message below SQL Server 2016. Removed when the source has no keys any more.
- `PartitionSchemes.sql`: the partition functions and schemes the source's tables and indexes are stored on, with their boundaries and filegroups. Each is created only where it is missing; one that exists on the target is left exactly as it is, boundaries and all, so splitting and merging stay yours. The filegroups are the source's and must exist on the target. Removed when nothing in the source is partitioned.

Both are written when the tables are extracted.

A prerequisite script is rewritten in full on every extraction. Change the source database rather than the file: `--Validate` warns about an edit the next extraction would overwrite (`SS-GEN-001`). Schema templates do not get one, because what they create belongs to the database. See [the Prerequisites folder](schema-packages.md#sql-server-default-folders).

---

## Security Policies (SQL Server)

Each row-level security policy is written to `SecurityPolicies/<schema>.<policy>.sql` with its filter and block predicates, `STATE`, `SCHEMABINDING` and `NOT FOR REPLICATION`. The predicate functions are ordinary functions and extract with them; a schema-bound one goes to `SchemaBound Functions/`, which deploys first.

A policy script compares the live policy with the extracted one when it runs. It creates the policy when it is missing, leaves it alone when it matches, and re-creates it when it differs, inside a transaction, so the table is never unprotected in between. SQL Server allows one enabled policy per table, so where a tenant's policy also covers a shared table, the next tenant's policy script fails (error 33264) and that tenant's deploy with it: give the shared table a policy of its own, in a template that is not a schema template. A policy the package does not have is left alone, as with every scripted folder. Below SQL Server 2016 the script skips itself with a message.

---

## Package Initialization

The first extraction is where your schema package is born. When SchemaTongs runs against a path that doesn't yet contain a schema package, it creates the full structure:

1. Creates the product directory at `Product:Path`.
2. Generates `Product.json` with the configured product name, the `Platform` from `Source:Platform`, and a `<TemplateName>Db` script token holding the source database's name. It writes no `ValidationScript`, so the package deploys to any server of that platform; add one when deployments should check they reached the right server (see [ValidationScript](schema-packages.md)).
3. Creates the template directory under `Templates/<TemplateName>/`.
4. Generates `Template.json` with a `DatabaseIdentificationScript` targeting the source database.
5. Creates all standard script folders for the active platform (see [Default Folders](schema-packages.md#default-folders)).
6. Creates a `.json-schemas/` directory with JSON Schema validation files generated **on the fly** from the live engine types.
7. Writes a `$schema` reference into each package JSON, pointing at the matching file from step 6, so editors validate the package with no per-user configuration.

On subsequent runs against an existing package, SchemaTongs overwrites object scripts and table definitions with the current database state. It does not modify the content of `Product.json` or `Template.json` -- if you change `Platform`, `Name`, or `TemplateOrder` after the first extraction, or add keys of your own, those edits stick. Extracting a template the product does not list yet adds it to `TemplateOrder` and adds its `<Template>Db` script token, and nothing else. The one exception is the `$schema` reference from step 7: it is added if absent and otherwise left alone, which means **a reference you deleted on purpose is written again on the next run** -- there is no record distinguishing it from one that was never there.

### Helper procedures

SchemaTongs maintains lightweight helper procedures in the source database under the `SchemaSmith` schema -- installing or refreshing them on every run where writes are allowed, and, against a read-only target, verifying them instead (see [Extracting from a Read-Only Replica](#extracting-from-a-read-only-replica)). These procedures generate the JSON representation of tables and views and are used internally by the extraction adapter. They're read-only, schema-prefixed, and excluded from extraction output.

---

## Column and object order

Two settings decide the sequence of the lists inside an extracted table file — `Columns`, `Indexes`,
`ForeignKeys`, `CheckConstraints` and, on SQL Server, `Statistics`, `XmlIndexes`, `SpatialIndexes` and `JsonIndexes`. They answer different
questions and compose without conflict.

### PreserveExistingOrder (default `true`)

When SchemaTongs overwrites a table file that already exists, every entry still present keeps the position
that file gave it. Entries the database no longer has drop out. Entries that are genuinely new are appended
using `ObjectOrder`.

The point is that re-extracting should produce a diff of what actually changed. Without this, a one-column
change arrives buried in a whole-file reshuffle — and a package whose ordering was arranged by hand loses
that arrangement every time it is refreshed.

> **This does not change your database.** It preserves the order *in the file*. It does **not** make a
> deployed table's physical column order match the package — reordering the columns of an existing table
> is a change to the table, not a formatting preference, and is a separate opt-in
> ([`RebuildPolicy`](configuration.md#rebuildpolicy) `OnOrderMismatch`), carried out by a table rebuild or, on
> MySQL and MariaDB under `OnlineApply` `Prefer` or `Require`, by moving the columns in place. If you have never
> re-extracted over an existing file, this setting has no effect on anything.

Set it to `false` to have every extraction re-sequence the whole file from scratch using `ObjectOrder`.

### ObjectOrder (default `Physical`)

`Physical` writes the columns in the table's own order. It is the default because SchemaQuench creates a new
table with its columns in file order: a table deployed fresh from the package then has the same column order
as the table it came from, so code that relies on position -- an `INSERT` without a column list, a
`SELECT *` read by ordinal -- behaves the same against both.

`Name` sorts the columns alphabetically instead. It is stable: the same table extracts identically whichever
server it came from, and it does not shift when a source table's column order changes. Two points worth
knowing:

- It applies to the **column list only**. Indexes, foreign keys, check constraints and statistics have no
  ordinal that anyone authors toward, so those stay alphabetical either way.
- The physical order is a property of *that* database. The same logical table on another server can order
  its columns differently, so a package extracted with `Physical` is not guaranteed to match elsewhere.

Because `PreserveExistingOrder` defaults to `true`, `ObjectOrder` decides a **first** extraction and any
newly-added entries after that. Once a file exists, its order is what survives.

### Calling the extraction procedures directly

The procedures SchemaTongs uses are usable by hand, and they take the same choice. The mechanism differs by
engine because of what each engine's stored routines support:

```sql
-- SQL Server
EXEC SchemaSmith.GenerateTableJSON @p_Schema = 'dbo', @p_Table = 'Customer', @p_ObjectOrder = 'Physical';

-- PostgreSQL
SELECT "SchemaSmith"."GenerateTableJSON"('public', 'customer', 'Physical');

-- MySQL and MariaDB: a session variable, because their stored procedures cannot
-- declare default parameter values -- adding a parameter would break every existing CALL.
SET @SchemaSmith_ObjectOrder = 'Physical';
CALL SchemaSmith_GenerateTableJSON('mydb', 'customer');
```

Omit the argument (or leave the session variable unset) and you get `Name`. SchemaTongs always passes the
order explicitly, so the tool's own default is `Physical`.
> **Called by hand, the argument reorders columns only.** The setting orders a table's other object
> lists too — indexes, foreign keys, check constraints, and on SQL Server statistics and XML indexes
> — but SchemaTongs sequences those itself after the procedure returns. So a direct `CALL` with
> `Physical` gives you physical *column* order and leaves the rest as the procedure emitted them.


---

## CheckConstraintStyle

The `Product:CheckConstraintStyle` setting controls how check constraints are represented in extracted table JSON. It only takes effect when creating a new `Product.json` -- on existing products, the style is read from the product file itself.

**SQL Server and PostgreSQL only.** MySQL always extracts check constraints table-level, into the `CheckConstraints` array, whatever this setting says: its catalog cannot attribute a check to a column, and a column `CheckExpression` is not accepted there. MariaDB extracts a column-level check -- the one MariaDB names after its column -- as that column's `CheckExpression`, and every other check table-level, whatever this setting says. See [Check Constraints](table-json.md#check-constraints).

### ColumnLevel (default)

Each check constraint is stored as a `CheckExpression` property on the column it applies to:

```json
{
  "Name": "[Status]",
  "DataType": "varchar(20)",
  "CheckExpression": "[Status] IN ('Active','Inactive','Pending')"
}
```

### TableLevel

All check constraints are promoted to named entries in the table's `CheckConstraints` array:

```json
{
  "CheckConstraints": [
    {
      "Name": "[CK_Orders_Status]",
      "Expression": "[Status] IN ('Active','Inactive','Pending')"
    }
  ]
}
```

`TableLevel` style preserves the original constraint names from the database. Use it when constraint naming matters for your deployment process or when you have multi-column check constraints.

If the config specifies a different style than what is already in `Product.json`, SchemaTongs logs a warning and extracts using the style from the existing product file. To change styles on an existing product, update `Product.json` directly.

---

## ModuleSyntax

`ShouldCast:ModuleSyntax` chooses the statement form every SQL Server module script is written in: views, functions, procedures, table triggers and database DDL triggers.

| Value | Written form | Runs on |
|---|---|---|
| `CreateOrAlter` (default) | `CREATE OR ALTER <kind> ...` | SQL Server 2016 SP1 (`13.0.4001`) and later |
| `Legacy` | `IF OBJECT_ID(...) IS NULL EXEC('CREATE <kind> ... stub')`, `GO`, then `ALTER <kind>` with the full body | Every supported version, 2008 included |

Use `Legacy` when the package will deploy to a server below 2016 SP1, where `CREATE OR ALTER` is a syntax error. When the source server is itself below 2016 SP1 and the setting is `CreateOrAlter`, SchemaTongs says so in one line; the run is not a warning, since the package may be meant for a newer server. The stub mirrors the object's kind, a function's shape (scalar, inline or multi-statement table) and a trigger's firing mode and first event, because `ALTER` cannot change those; the `ALTER` then carries the real definition. A guarded stub needs no `IF EXISTS ... DROP`, so a redeploy never removes the object. `--Validate` warns (`SS-VER-002`) when a package's `MinimumVersion` admits a pre-SP1 build and its scripts still use `CREATE OR ALTER`. Script validation, schema-template extraction and SchemaQuench's unchanged-object skip treat both forms alike.

## ScriptDynamicDependencyRemovalForFunctions

Deprecated; the setting does nothing and SchemaTongs warns when it is `true`. It used to write a preamble into every function script that dropped whatever mentioned the function's name before `CREATE OR ALTER` ran, on every deploy. SchemaQuench now does the only part of that which was ever needed: when a changed function or view is blocked by schema-bound dependents, the deploy drops the ones the package declares and later steps put them back, and it stops with the dependents named when the package does not declare them. See [Schema-Bound Dependents](schemaquench.md#schema-bound-dependents) in the SchemaQuench reference. Remove the setting from `SchemaTongs.settings.json`.

## Encrypted Object Handling (SQL Server)

When SchemaTongs encounters an encrypted object on SQL Server (a function, view, stored procedure, or trigger whose definition in `sys.sql_modules` is `NULL`), it logs a warning, skips the object, and excludes it from orphan detection. Encrypted objects can't be extracted because the engine doesn't expose their source text. If you need these objects in your schema package, script them manually and add the files to the appropriate folder.

---

## Excluded Objects

SchemaTongs automatically excludes the platform's system schemas and internal infrastructure:

- **System objects** -- Anything flagged as system-shipped by the source engine.
- **System schemas** -- `sys` and `INFORMATION_SCHEMA` (SQL Server); `pg_catalog`, `information_schema`, `pg_toast`, and the per-session `pg_temp_*` / `pg_toast_temp_*` schemas (PostgreSQL). On MySQL, SchemaTongs is single-schema-scoped: it extracts only the schema named in `Source:Database`, so the system schemas (`mysql`, `information_schema`, `performance_schema`, `sys`) are simply outside scope unless you point at one explicitly.
- **User schemas are NOT excluded.** SQL Server's `dbo` and `guest`, and PostgreSQL's `public`, are user schemas. Their tables, views, procedures, functions, triggers, and types are all extracted normally. The shipped Northwind demo lives under `dbo` and round-trips end to end.
- **Unlogged tables are NOT excluded** (PostgreSQL) -- an `UNLOGGED` table is extracted with `"PersistenceType": "Unlogged"`; only session temporary tables are left out.
- **SchemaSmith infrastructure** -- All objects in the `SchemaSmith` schema, or named `SchemaSmith_*` on MySQL and MariaDB (the helper procedures SchemaTongs and SchemaQuench deploy). Files you keep there, such as the recycle-bin hooks, are left alone by [Orphan Detection](#orphan-detection).
- **Schema-creation script gaps (SQL Server)** -- The pass that emits `Schemas/*.sql` scripts additionally skips system-shipped schemas (`schema_id <= 4`, which covers `dbo`, `guest`, `INFORMATION_SCHEMA`, `sys`) and database-role schemas (names matching `db[_]%`). Object extraction under those schemas is not affected -- the gap is only in the standalone `CREATE SCHEMA` scripts.
- **Replication artifacts** (SQL Server) -- Tables prefixed with `MSPeer_` or `MSPub_`.
- **Legacy system tables** (SQL Server) -- `dtproperties` and `sysdiagrams`.
- **FileTables and external tables** (SQL Server) -- a FileTable's shape comes from its FILESTREAM share and an external table's from its external data source, so a table file of their columns would deploy as an ordinary table. Each is named in a warning and counted as skipped. Create them with a script in the template's `After` slot.
- **Numbered procedures** (SQL Server) -- `dbo.p;2` and later numbers of a procedure, deprecated since SQL Server 2008. SchemaTongs extracts `dbo.p` itself, which is `;1`, and names each later number in a warning, counted as skipped.
- **JavaScript routines** (MySQL) -- a routine written in another language than SQL (`LANGUAGE JAVASCRIPT`, which needs MySQL Enterprise's MLE component) cannot be created on a server without that component, so each is named in a warning and counted as skipped.
- **Extension members** (PostgreSQL) -- Every object an installed extension owns (`pg_trgm`'s functions, PostGIS's `spatial_ref_sys`, an extension's types, operators and views). They belong to the extension, which is a prerequisite of the target database, not to the package. The run log says how many were skipped per extension.
- **Base types, operator classes and families, text search parsers and templates** (PostgreSQL) -- each needs support functions compiled into a server library, so a package cannot create one on an empty database; they normally come with an extension (above). Each is named in a warning and counted as skipped. An operator class's own family is not named twice.
- **Inheritance children and typed tables** (PostgreSQL) -- table inheritance (`INHERITS`) and typed tables (`OF type`) are not modelled, so each is skipped at extraction with a warning naming it, and its triggers and rules are left out with it; the rest of the database extracts and the run exits `1`, as for any skipped object. Written as a plain table, a child would lose the columns it inherits and a typed table its type. The parent is extracted, and DataTongs reads only its own rows (`FROM ONLY`).
- **What a PostgreSQL partition has of its own** -- a partitioned table is extracted with its partitions under `Partitioning` (see [Partitioning (PostgreSQL)](table-json.md#partitioning-postgresql)), and a partition gets no file of its own. What a partition has that its parent did not give it is left out, and a warning names it: an index, check, foreign key, statistics object, trigger or policy, row-level security, a default or `NOT NULL` that differs from the parent's, a comment on the partition or a column, and storage parameters. A trigger on the partitioned table is extracted; the copies PostgreSQL clones onto each partition are not. A partitioned table with a partition in another schema, or a foreign-table partition, cannot be declared, so it is skipped with a warning.

---

## Schema-Template Extraction

You have N tenant schemas hand-replicated inside one database. One is the canonical copy. Instead of maintaining those copies by hand, point SchemaTongs at the canonical schema, give it the name, and it extracts a schema template: unqualified filenames, source-schema references rewritten to `{{SchemaName}}`, and a `Template.json` stub wired for schema-level fan-out. SchemaQuench can then govern every tenant schema from that single template.

Schema-template extraction is supported on **SQL Server and PostgreSQL only**. MySQL and MariaDB have no schema-inside-database concept -- use `DatabaseIdentificationScript` with a database-per-tenant template instead.

### Activation

Two settings activate schema-template extraction mode — `Source.Schema` in the `Source` section and `SchemaIdentificationScript` in the `Template` section of `SchemaTongs.settings.json`:

```json
{
  "Source": {
    "Schema": "tenant_acme"
  },
  "Template": {
    "Name": "TenantBody",
    "SchemaIdentificationScript": ""
  }
}
```

| Field | Type | When set |
|---|---|---|
| `Source:Schema` | string | Required. Non-empty value activates schema-template extraction mode. The value is the schema to extract from the source database (e.g. `"tenant_acme"`). |
| `Template:SchemaIdentificationScript` | string | Optional. Written verbatim into the generated `Template.json`. When blank, SchemaTongs generates a stub that returns the source schema as a single row so you can quench-test the package immediately. |

`Source:Schema` is the switch. When it is empty (the default), SchemaTongs behaves exactly as it always has. When it is non-empty, schema-template mode activates and all transformations in this section apply.

See [Schema Templates](schema-packages.md#schema-templates) for the full `Template.json` property reference.

### Transformations

In schema-template mode, SchemaTongs rewrites extracted content so it is schema-agnostic before it lands on disk.

| Output element | Regular mode | Schema-template mode |
|---|---|---|
| **Filename** | `tenant_acme.Customers.json` | `Customers.json` (schema prefix dropped) |
| **JSON `Schema` field** | Set to source schema | Omitted -- engine fills `{{SchemaName}}` at template load |
| **FK `RelatedTableSchema`** | Set to actual reference schema | Omitted when it matches the source schema; preserved as-is for cross-schema FKs |
| **SQL bodies** | Object names emitted as `tenant_acme.Obj` | Source-schema-qualified refs rewritten to `[{{SchemaName}}].Obj` on SQL Server and `"{{SchemaName}}".Obj` on PostgreSQL; cross-schema refs (`dbo.Countries`, `public.LookupTable`) preserved literally |
| **Expression fields in JSON** | Emitted as-is | `Default`, `CheckExpression`, `ComputedExpression`, `FilterExpression`, `GenerationExpression`, PostgreSQL index column expressions, exclude-constraint elements, statistics expressions, policy expressions and the partition key are rewritten through the same source-schema substitution |
| **Column and domain `DataType`** | `tenant_acme.customer_tier`, `tenant_acme.Phone`, `tenant_acme.[My Code]` | `"{{SchemaName}}".customer_tier`, `[{{SchemaName}}].Phone`, `[{{SchemaName}}].[My Code]`, `XML([{{SchemaName}}].[NoteSchema])`: a type in the source schema is each tenant's own; a type in another schema is kept. A SQL Server alias type's name is bracketed only where SQL needs it (a space, dot, parenthesis or reserved word) |
| **SQL Server history table, ledger view, edge nodes** | Named with the source schema | `HistoryTableSchema` and the ledger view's `Schema` omitted when they are the source schema (they default to the table's); an edge constraint's node tables written without it |
| **Guards and descriptions in written scripts** | `N'tenant_acme'` in the existence check and the description commands | `N'{{SchemaName}}'`, so each tenant's script checks for and describes its own object |
| **SQL Server security policies and synonyms** | The source schema's name throughout | `{{SchemaName}}` throughout, inside the script's literals too, so each tenant gets its own policy on its own tables. A synonym's target in the source schema becomes the tenant's own; one in another schema or database is kept |

The rewriter handles three identifier forms for the source schema:

- SQL Server: `[tenant_acme].[Customers]`, `tenant_acme.Customers`, `"tenant_acme"."Customers"`
- PostgreSQL: `"tenant_acme"."Customers"`, `tenant_acme.Customers`

All collapse to the token quoted as the engine quotes a name, `[{{SchemaName}}].<name>` on SQL Server and `"{{SchemaName}}".<name>` on PostgreSQL, preserving the original quoting style on the object name, so a tenant whose name needs quoting deploys: one with a capital letter on PostgreSQL, a space or a hyphen on SQL Server. References to any other schema are left untouched. A template extracted before 2026.12.0 wrote a bare `{{SchemaName}}.`; extracting it again gives the quoted form, a one-time difference in every rewritten line. `--Validate` reports a bare token that names an object (`SS-TOK-005`).

> **Note:** The rewriter masks single-quoted string literals before substitution, so a source-schema name embedded inside a `'...'` literal you wrote, such as dynamic SQL, is preserved verbatim; only the literals SchemaTongs itself writes, in a guard, a description command, a security policy script or a synonym script, are given `{{SchemaName}}`. PostgreSQL dollar-quoted blocks (`$tag$...$tag$`) are not recognized as literals -- content inside them is treated as ordinary SQL and is subject to rewriting. This is a known limitation; the unqualified-identifier audit (below) surfaces affected files for review.

### Unqualified ids

Unqualified identifiers in extracted SQL bodies are left untouched. SchemaTongs cannot safely determine whether `Foo` refers to `tenant_acme.Foo` or to a shared schema without semantic analysis of the full SQL context.

After extraction, SchemaTongs emits one warning listing every `.sql` file containing unqualified object references, along with 1-based line numbers (this one is from SQL Server; on PostgreSQL it names `"{{SchemaName}}".`):

```
The following extracted files contain unqualified object references. Review them
and add `[{{SchemaName}}].` qualification where the reference targets the iteration
schema. Unqualified references that target a shared schema (built-in functions,
shared lookup tables) can stay as-is — make that decision deliberately, because
the deployed engine does not set a default schema per iteration.

  - Procedures/UpdateCustomer.sql: lines 14, 27, 43
  - Functions/CalculateTotal.sql: lines 8
```

This is a punch list, not a blocker. References that target a shared schema (`dbo`, `public`, a global lookup) can stay unqualified. References that target the tenant schema need the quoted token prepended: `[{{SchemaName}}].` on SQL Server, `"{{SchemaName}}".` on PostgreSQL. The decision is yours -- SchemaTongs never auto-prefixes.

### Generated stub

When `Source:Schema` is set and no `Template.json` exists yet at the output path, SchemaTongs creates a ready-to-use schema-template stub. For a SQL Server extraction with `Template.Name = "TenantBody"` and `Source.Schema = "tenant_acme"`:

```jsonc
{
  "Name": "TenantBody",
  "DatabaseIdentificationScript": "SELECT [Name] FROM master.sys.databases WHERE [Name] = N'{{TenantBodyDb}}'",
  "ScriptFolders": [ /* the platform's schema-template folder set */ ],
  "ScriptTokens": {},
  "SchemaIdentificationScript": "-- TODO: replace with a query returning the active iteration schemas.\n-- Placeholder uses the seed schema as a single-row example.\nSELECT 'tenant_acme' AS SchemaName"
}
```

The stub's `SchemaIdentificationScript` returns the source schema as a single row. This means you can run SchemaQuench immediately against the extracted package -- it deploys back to `tenant_acme` and validates the round-trip -- without writing any discovery SQL. Replace the stub with your real query when you are ready to fan out to all tenants.

The four schema-template fan-out fields -- `RequireAtLeastOneTarget`, `CreateSchemaIfMissing`, `AllowParallel`, and `ContinueOnSchemaFailure` -- are not emitted by the stub because each one matches its default (`true`, `false`, `true`, `true` respectively). The serializer omits default-value properties, and `Template.Load` reads the absent values back as their defaults. To override any of them, add the property explicitly to `Template.json`.

If `Template.json` already exists at the output path, SchemaTongs does not overwrite it. Your edits survive re-extraction.

### ShouldCast flags

These `ShouldCast` flags are forced off in schema-template extraction mode because the object types they control are database-scoped, not schema-scoped. They cannot fan out per-schema iteration and must live in a regular template earlier in `TemplateOrder`. SchemaQuench refuses a schema template that declares a folder for one of them.

**SQL Server:**

| Flag | Forced | Warning message |
|---|---|---|
| `ShouldCast:Schemas` | `false` | "schema objects ARE the iteration unit" |
| `ShouldCast:DDLTriggers` | `false` | "DDL triggers are database-scoped" |
| `ShouldCast:Catalogs` | `false` | "full-text catalogs are database-scoped" |
| `ShouldCast:StopLists` | `false` | "full-text stop lists are database-scoped" |

**PostgreSQL:**

| Flag | Forced | Warning message |
|---|---|---|
| `ShouldCast:Schemas` | `false` | "schema objects ARE the iteration unit" |
| `ShouldCast:Publications` | `false` | "publications are database-scoped" |
| `ShouldCast:Casts`, `ShouldCast:EventTriggers` | `false` | "casts and event triggers are database-scoped and have no schema" |

The warning fires when the flag was `true` (or at its default-true value). A quiet skip would be too surprising -- if you have `ShouldCast:Schemas: true` in your config and nothing appears under `Schemas/`, you deserve an explanation.

All other `ShouldCast` flags -- `Tables`, `Views`, `Functions`, `Procedures`, `TableTriggers`, and the PostgreSQL-specific type flags -- are honored in schema-template mode exactly as in regular mode.

### Round-trip

Once a schema template is extracted, re-running SchemaTongs against the same source schema with the same `Source.Schema` setting produces the same output. The extraction is deterministic: the same source objects, same rewriting rules, same filename conventions. This means you can automate re-extraction as part of your schema governance cycle without worrying about drift between runs.

The round-trip property also drives the integration test suite: extract `tenant_seed`, drop and recreate it empty, quench the extracted package with `SchemaIdentificationScript` returning `tenant_seed`, and compare the rebuilt schema to the original structurally. Every CI run exercises this path end to end on both SQL Server and PostgreSQL.

For the end-to-end walkthrough, see [Migrating from manual duplication](../guide/10-multi-tenant-deployments.md#migrating-from-manual-duplication) in the Multi-Tenant Deployments guide.

### Current limitations

- **One schema per run.** `Source.Schema` targets a single schema. To convert multiple canonical schemas, run SchemaTongs once per schema with different `Template.Name` values.
- **No auto-qualification.** The conservative audit warning is intentional. Unqualified identifiers are flagged for review; SchemaTongs never auto-prefixes them with `{{SchemaName}}.`.
- **No multi-schema refs.** Stored procedures referencing three or more schemas with conditional logic may need manual review after the rewrite pass. The audit warning surfaces those files.

---

## Related Documentation

- [Configuration Reference](configuration.md) -- Shared configuration system, CLI switches, settings file format, environment variable mapping
- [Schema Packages Reference](schema-packages.md) -- Package structure, default folders, JSON formats
- [Custom Properties](custom-properties.md) -- The `Extensions` carrier and how it's preserved through re-extraction
- [SchemaQuench Reference](schemaquench.md) -- Deployment tool that consumes the packages SchemaTongs creates
- [DataTongs Reference](datatongs.md) -- Reference data extraction
