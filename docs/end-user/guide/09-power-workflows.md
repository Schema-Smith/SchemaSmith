# Power Workflows

You've built your schema, validated it, and set up your deployment pipeline. Now it's time to handle the real-world complexity that every production system eventually demands. Script tokens let a single codebase span dev, staging, and production without manual edits. Multi-database products keep related databases in lockstep with a single deployment. DataTongs turns reference data into version-controlled, repeatable scripts. Custom metadata via `Extensions` drives deployment-time decisions. Secondary servers keep Availability Groups in sync. And execution slots give you precise control over exactly when each script runs. These are the features that let you deploy with confidence at scale -- solving problems that would otherwise require manual intervention or fragile scripting. And every one of them is in the Community offering, for every supported platform, free.

## Script tokens

Your product deploys to dev, staging, and production. One of your stored procedures needs to query a linked reporting database -- but the database has a different name in each environment. Hardcoding the name means maintaining three copies of the script. Script tokens solve this cleanly.

**Step 1: Define the token in Product.json.**

```json
{
  "Name": "MyProduct",
  "Platform": "SqlServer",
  "ScriptTokens": {
    "ReportingDB": "ReportingDev",
    "ReleaseVersion": "2.1.0"
  }
}
```

**Step 2: Use the token in your SQL scripts.**

```sql
CREATE OR ALTER PROCEDURE [dbo].[GetSalesReport]
AS
BEGIN
  SELECT s.OrderDate, s.Total, r.RegionName
    FROM [dbo].[Sales] s
    JOIN [{{ReportingDB}}].[dbo].[Regions] r ON s.RegionID = r.RegionID
END
```

**Step 3: Override per environment via environment variables.**

For deployment to staging or production, override any token without touching the config files:

```
SmithySettings_ScriptTokens__ReportingDB=ProdReporting
```

One script. Three environments. Zero manual edits between them.

Two tokens are always available automatically: `{{ProductName}}` (from `Product.json` Name) and `{{TemplateName}}` (from `Template.json` Name). Token replacement is case-insensitive.

### Advanced token tags -- the quiet superpower

This is where tokens go from "find and replace" to "deployment-time content engine." The *value* you give a token can start with a special tag that tells SchemaSmith to resolve it dynamically: read a file from disk, query the live server, or embed a specific table's JSON. These aren't teaser features -- they're in the tools today, free, for every supported platform.

**Embed a file's contents:**

```json
"ScriptTokens": {
  "ReferenceData": "<*File*>resources/reference-data.sql"
}
```

The `{{ReferenceData}}` token in any script resolves to the entire contents of `resources/reference-data.sql`. Long migration bodies can live in their own files and be included where needed.

**Embed a binary file as hex:**

```json
"ScriptTokens": {
  "DefaultLogo": "<*BinaryFile*>resources/logo.png"
}
```

`{{DefaultLogo}}` becomes the binary literal the target engine accepts -- a `0x...` literal for a `VARBINARY` insert on SQL Server, a `BYTEA` literal on PostgreSQL, a hex literal for a `BLOB` on MySQL and MariaDB.

**Query the target server at deployment time:**

```json
"ScriptTokens": {
  "ActiveTenants": "<*Query*>SELECT TenantId FROM dbo.Tenants WHERE Active = 1"
}
```

The query runs once against the actual server you're deploying to, and `{{ActiveTenants}}` resolves to a newline-separated list of tenant IDs. Your migration script can consume that list without any hardcoded environment knowledge.

**Embed one specific table's JSON:**

```json
"ScriptTokens": {
  "OrdersTable": "<*SpecificTable*>dbo.Orders"
}
```

Useful when a script needs to introspect exactly one table's shape -- a schema-aware stored procedure that builds audit triggers, for example, or a diagnostic query that reads column metadata.

And at the template level, the automatic tokens `{{TableSchema}}`, `{{IndexedViewSchema}}` (SQL Server), and `{{MaterializedViewSchema}}` (PostgreSQL) give you the entire current template's table or view model serialized as JSON -- ready to drop into a stored procedure call or a dynamic SQL generator.

For the full token reference -- scopes, custom-property tokens from `Extensions`, resolution order, every advanced tag -- see [Script Tokens Reference](../reference/script-tokens.md).

## Custom properties that drive behavior

Tokens aren't just for deployment parameters. Custom metadata you attach to your tables via the `Extensions` carrier becomes available as tokens in every expression field on that table and its components. This is where SchemaSmith starts to feel like a governance platform instead of just a deployment tool.

The `Extensions` property is an open JSON bag that lives on every entity in the schema package -- tables, columns, indexes, foreign keys, check constraints, all of them. Attach whatever your team cares about: data classification tags, team ownership, replication configuration, sensitivity flags. (Not the environment: a custom property is part of the package, so it reads the same everywhere. The environment comes from a script token each environment overrides.) One declaration rides through source control, survives SchemaTongs re-extraction, and flows into every `ShouldApplyExpression` on that component.

**Declare once:**

```json
{
  "Name": "[Orders]",
  "Extensions": {
    "DataClassification": "PII",
    "OwningTeam": "Identity"
  },
  "Indexes": [
    {
      "Name": "[IX_Orders_AuditCreatedAt]",
      "IndexColumns": "[CreatedAt]",
      "ShouldApplyExpression": "'{{Table.DataClassification}}' = 'PII' AND '{{DeployEnvironment}}' = 'Production'"
    }
  ]
}
```

**Consume everywhere:** `{{Table.DataClassification}}`, together with a `DeployEnvironment` script token each environment overrides, decides whether the audit index is created. `{{Table.DataClassification}}` could drive a script token that generates masking policies. `{{Table.OwningTeam}}` could drive ownership tags. A component's own `Extensions` keys flatten to `{{KeyName}}`; the parent table's `Extensions` keys are available as `{{Table.KeyName}}` anywhere inside that table.

**Full table graph as JSON.** At the template level, the automatic `{{TableSchema}}` token carries the entire current template's table graph serialized as JSON -- every table, every column, every index, all your `Extensions` metadata included. A migration script can consume this token, parse it in-engine (via `JSON_VALUE`, `json_each`, or `JSON_TABLE` depending on platform), and drive behavior entirely from your declared metadata. Write a single script that reads column-level sensitivity flags and generates dynamic masking policies. Write a procedure that reads team-ownership tags and builds an audit trail. The metadata lives in your schema package, travels through source control, and gets acted on at deployment time -- without any external tooling.

**Extensions round-trip.** When SchemaTongs re-extracts a table from the live database, it preserves the `Extensions` bag from your original table JSON. Your custom properties aren't lost to the extraction cycle -- they round-trip intact.

See [Custom Properties](../reference/custom-properties.md) for the full mechanism -- scoping, nested objects, array flattening, preservation through SchemaTongs re-extraction, and the JSON Schema validation pattern for team governance.

## Extensions as a source of truth

The section above put custom metadata to work *gating* deployments -- a flag on a table decides whether an index gets built. But the same metadata is readable as a whole. A deploy-time script can read your *entire* model -- every table, every column, and every `Extensions` bag you hung on them -- and derive something new from it on each quench. This is where a schema package stops merely describing structure and becomes the single source of truth your other tooling reads from.

The `{{TableSchema}}` token from [Script tokens](#script-tokens) above is the key: it hands a script the whole template's table model as JSON, every `Extensions` bag intact. Shred it in a deploy-time script -- `OPENJSON` on SQL Server, `json_each` on PostgreSQL, `JSON_TABLE` on MySQL and MariaDB -- and walk the tables, reading their metadata (the sample is T-SQL; the shape is the same with the other engines' JSON table functions):

```sql
-- Read the whole model; keep only the tables your metadata flagged:
SELECT t.[value]
FROM OPENJSON(N'{{TableSchema}}') AS t
WHERE JSON_VALUE(t.[value], '$.Extensions.ReplicationEnabled') = 'true';
```

Because the script runs on every deploy and reads the live model, whatever it builds can never drift from the schema it is derived from. Two patterns show the range:

**A data dictionary.** Tag your tables and columns with the facts a governance team cares about -- a business domain, a data owner, a sensitivity level -- and a deploy-time script shreds the `Extensions` and `MERGE`s a queryable `DataDictionary` table on every quench. New column, new row; renamed column, updated row; dropped column, gone. It is *computed* from the schema, so it stays in step -- unlike the spreadsheet that was right the day it was made and wrong ever since. Works the same on every engine.

**A provisioned replica.** Mark which tables replicate -- `"ReplicationEnabled": true` on the ones that belong on a reporting subscriber -- and a deploy-time script filters the model to the marked set and provisions the subscriber's schema to match. Changing what replicates is a one-flag edit on the model, not a hand-cut DDL script that falls behind. (SQL Server, where one connection can reach a second database.)

The move is the same in both: declare the fact once, on the object it is true of, and let a script derive the rest on every deploy. Structure, governance metadata, replication intent -- all in the same file, under the same review, in the same source control.

For the token that makes it work, see [Script Tokens](../reference/script-tokens.md); for the metadata carrier, see [Custom Properties](../reference/custom-properties.md).

## Conditional deployment with ShouldApplyExpression

`ShouldApplyExpression` is how you declare "this thing only exists in certain places." It lives on tables, columns, indexes, foreign keys, check constraints, indexed views, materialized views, full-text indexes -- every structural component. Before deploying any component with a `ShouldApplyExpression`, SchemaQuench resolves the tokens, runs the expression against the target database, and when the result is false leaves the component out of this deploy. Out means not declared: a component that does not exist yet is not created, and one that already exists is dropped, exactly as if it had been deleted from the package. A gate is a declaration about the target, not a pause -- see [A gate that turns off an existing object](../reference/schemaquench.md#a-gate-that-turns-off-an-existing-object).

```json
{
  "Name": "[LargeTextColumn]",
  "DataType": "NVARCHAR(MAX)",
  "Nullable": true,
  "ShouldApplyExpression": "SERVERPROPERTY('EngineEdition') NOT IN (5, 8)"
}
```

This column exists on on-prem SQL Server but not Azure SQL Database. One table definition, two deployments, no per-environment file copies.

```json
{
  "Name": "[IX_Orders_ReplicaOptimized]",
  "IndexColumns": "[OrderDate], [CustomerId]",
  "ShouldApplyExpression": "DB_NAME() LIKE '%_replica'"
}
```

An index that only exists on tables whose database name ends with `_replica`. Trivial to declare, impossible to get wrong, reviewable in the PR diff.

Full-text indexes (SQL Server) take this one step further: declare an **array** of full-text variants on a table -- each with its own catalog and a `ShouldApplyExpression` -- and each target deploys only the variant that matches it. One schema package, region-specific full-text catalogs, no per-environment package forks.

### Naming your variants

When a component carries several same-named variants gated by mutually exclusive expressions, give each one a `VariantName`. The expression says *when* a variant applies; the name says *why* it exists -- and that name is how a human (or a downstream tool) tells two complex, SQL-gated variants apart at a glance.

```json
"Indexes": [
  {
    "Name": "[IX_Orders_Region]",
    "VariantName": "Modern engines",
    "IndexColumns": "[Region]",
    "FilterExpression": "[Region] IS NOT NULL",
    "ShouldApplyExpression": "{{ServerMajorVersion}} >= 16"
  },
  {
    "Name": "[IX_Orders_Region]",
    "VariantName": "Legacy engines",
    "IndexColumns": "[Region]",
    "ShouldApplyExpression": "{{ServerMajorVersion}} < 16"
  }
]
```

Both variants share a name and target the same column, but only one matches any given server. When the matching variant deploys, its name rides along in the log:

```
  Creating index dbo.Orders.IX_Orders_Region (variant: Modern engines)
```

The same `(variant: ...)` suffix appears in WhatIf output, so a dry run tells you exactly which variant *would* be applied to each target -- before you commit to it. `VariantName` is metadata only: it has no effect on what gets deployed, it just makes the deployment legible. It's an optional label, up to 128 characters, and it round-trips through SchemaTongs re-extraction alongside the rest of the variant set.

For deploying a partial package of migration scripts to fix a specific production issue, see [Operational Profiles](07-cicd-integration.md#operational-profiles) in the CI/CD chapter and [Partial-Package Deployments (Data Fixes)](../reference/schemaquench.md#partial-package-deployments-data-fixes) in the SchemaQuench reference.

### Conditional deployment: whole table vs. within a table

`ShouldApplyExpression` works at more than one level, and it helps to keep them straight:

- **Within a table.** Columns, indexes, foreign keys, check constraints, statistics, and the other components inside a table file can each declare conditional variants -- same name, mutually exclusive expressions -- and the matching one is chosen per target. These variant sets are fully preserved when SchemaTongs re-extracts the table.
- **A table's data.** A table's `DataDelivery` block works differently from the components above: it can be an array of gated deliveries, but *every* delivery whose gate passes applies -- not just one match. That's what makes additive patch slices possible alongside mutually-exclusive environment variants. See [Gating deliveries by environment](#gating-deliveries-by-environment) below.
- **The whole table.** A table-level `ShouldApplyExpression` gates the entire table present-or-absent on a given target, and that gating round-trips through extraction too.
- **A whole folder.** A product- or template-level script folder can carry a `ShouldApplyExpression`, so an entire folder of scripts deploys or is skipped per target -- a folder gated on `SELECT {{ServerMajorVersion}} >= 800` that deploys only to the MySQL 8.0 and later targets of a package that also serves the 5.7 line, a `Jobs/` folder skipped on Azure SQL, or `TableData/TestData/` kept out of production. Its tokens are resolved before evaluation, like every other gate. See [Conditional Deployment](../reference/schemaquench.md#shouldapplyexpression-and-conditional-deployment).

**Recommendation:** to vary a table's *structure* by target, prefer component-level variants inside a single table file (or give the structurally different tables distinct names). Two separate same-named whole-table variant files will deploy correctly, but SchemaTongs normalizes a table to one file per name on extraction, so a multi-file same-named-table layout isn't reproduced when you re-extract.

### Staged rollouts

Some changes cost too much to make inside a deployment window: moving a full-text index to a new catalog repopulates it, and converting a large table to columnstore rewrites it. Teams run these by hand, a few databases per maintenance window, over weeks. The hard part is the package in the meantime. Declare the new shape and the next deploy forces the conversion on every database at once; keep the old shape and the next deploy undoes the conversions already done. The usual escape is to pull the table out of source control until the rollout finishes -- and then remember to put it back.

Conditional variants remove the dilemma. Declare both shapes, and let each database's current state pick the one that applies:

```json
"FullTextIndex": [
  {
    "VariantName": "Before conversion",
    "FullTextCatalog": "[FT_Docs]",
    "KeyIndex": "[PK_Document]",
    "Columns": "[Title],[Body]",
    "ShouldApplyExpression": "EXISTS (SELECT 1 FROM sys.fulltext_indexes fi JOIN sys.fulltext_catalogs c ON c.fulltext_catalog_id = fi.fulltext_catalog_id WHERE fi.object_id = OBJECT_ID('dbo.Document') AND c.name = 'FT_Docs')"
  },
  {
    "VariantName": "Converted",
    "FullTextCatalog": "[FT_Docs_v2]",
    "KeyIndex": "[PK_Document]",
    "Columns": "[Title],[Body]",
    "ShouldApplyExpression": "NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes fi JOIN sys.fulltext_catalogs c ON c.fulltext_catalog_id = fi.fulltext_catalog_id WHERE fi.object_id = OBJECT_ID('dbo.Document') AND c.name = 'FT_Docs')"
  }
]
```

The old shape applies only where the old shape is already deployed; the new shape applies everywhere else. Write the gates that way round. When no variant matches, the table gets no full-text index at all (see [Full-Text Index](../reference/table-json.md#full-text-index-sql-server)), so the two gates must cover every state a database can be in -- including a brand-new database with no index yet. The rollout then runs in four steps:

1. **Ship both variants.** Every deploy leaves each database in the shape it already has. A database still on `FT_Docs` matches the first variant, a converted one matches the second, and on both the deploy does no full-text work: nothing dropped, nothing repopulated. The rest of the release deploys as usual.
2. **Convert out of band.** DBAs run the conversion in their own maintenance windows, at their own pace -- here, drop the full-text index and create it again on `FT_Docs_v2`. No deploy has to wait for them, and none undoes their work.
3. **New databases skip it.** A database with no full-text index does not match the old shape's gate, so its first deploy creates the index on the new catalog, logged as `Adding fulltext index on [dbo].[Document] (variant: Converted)`. It never needs converting.
4. **Remove the old variant.** Once every database is converted, replace the array with the single new definition. The package holds the final shape, and source control was accurate the whole way through.

> **Warning:** Removing the old variant while any database still has the old shape makes the next deploy convert it -- inside the deployment window, which is what the staged rollout exists to avoid. Run `--WhatIf` first: each database still on the old shape shows `Dropping fulltext index on [dbo].[Document]`.

**When the deploy can convert.** If a deployment window *is* a safe slot for the conversion, the gates can read a control table instead of the live shape, so a DBA schedules each database by setting a row and the deploy performs the conversion itself. Keep the new shape's gate true once a database has converted -- for example, "the row is set or the new shape is already deployed" -- or clearing the row later would convert it back. Gating on the live shape, as above, keeps scheduling out of the package entirely, which suits a change that takes most of a window.

The worked example is a full-text catalog move on SQL Server; the same two-variant shape applies to any component that takes conditional variants.

### Runtime sentinel skip

Sometimes the skip decision can't be expressed as a static expression in the package at all -- it depends on something only the target server can answer at the moment the script runs. Is this database on a replica? Did a prior script's data migration land correctly? Is this a tenant that hasn't opted into a feature yet? `ShouldApplyExpression` covers those cases when the answer is a SQL query. But if the logic is inside the script itself -- reading row counts, calling a stored procedure, checking a role membership, branching on a version+edition combination -- you need the script to decide at runtime.

Raise the sentinel error and SchemaQuench treats the script as an intentional skip, not a failure:

```sql
-- SQL Server
IF SERVERPROPERTY('EngineEdition') NOT IN (5, 8)
    RAISERROR('SCHEMASMITH: SHOULD NOT APPLY', 16, 1);
```

```sql
-- PostgreSQL
DO $$
BEGIN
    IF current_setting('server_version_num')::int < 150000 THEN
        RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY';
    END IF;
END;
$$;
```

```sql
-- MySQL
SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY';
```

SchemaQuench recognizes the exact message `SCHEMASMITH: SHOULD NOT APPLY` (trimmed, case-insensitive, matched as the entire message). It logs the skip and moves on -- the deployment succeeds. Any other error still surfaces as a real failure.

> **Warning:** SQL Server severity matters. `RAISERROR` at severity ≤ 10 is an informational message, not an error -- SchemaQuench never sees it and the script continues executing. **Use severity ≥ 11** (16 is the conventional choice) so the raise is an abort-level error that SchemaQuench can catch.

**Any batch may carry the sentinel** -- not just the top of the script. Earlier batches that already ran are committed (the engine does not wrap the script in a transaction). The sentinel stops the rest of the script; the work those earlier batches did is preserved. "Do real setup in early batches, then decide later batches shouldn't apply" is fully supported -- you own the partial-work semantics. A transaction the script itself opened and has not ended is [rolled back](../reference/schemaquench.md#transactions-in-scripts).

**Run-once scripts record a sentinel skip as completed.** A migration script that raises the sentinel is recorded in `CompletedMigrationScripts` just like a script that ran normally -- it will not be retried on the next deployment. The skip decision is per-database, so a database with different state re-evaluates independently.

**Which script surfaces honor the sentinel:** Before/After scripts, object scripts (procedures/views/functions), migration scripts, and `[ALWAYS]` scripts all respect the sentinel. Validation scripts do not -- a validation should express "N/A here" through its own conditional logic, and it must still fail on a real error. Tool-generated SQL does not raise the sentinel; use `ShouldApplyExpression` on the component instead.

Think of the sentinel as the `ShouldApplyExpression` for logic that can only run inside the script. Use `ShouldApplyExpression` when a single SQL expression makes the call; use the sentinel when the script needs to inspect, branch, or call procedures before it can decide.

For the full mechanics -- match rules, per-platform raise forms, slot coverage table -- see [SchemaQuench -- Script-Level Runtime Skip](../reference/schemaquench.md#script-level-runtime-skip).

## Multi-database products

Some applications span more than one database -- a main transactional database plus a reporting database, or a primary database plus an audit log. SchemaSmith handles this as a single product with multiple templates. One quench, all databases updated.

**Product.json defines the deployment order:**

```json
{
  "Name": "MyProduct",
  "Platform": "SqlServer",
  "TemplateOrder": ["Main", "Reporting"],
  "ScriptTokens": {
    "MainDB": "AppMain",
    "ReportingDB": "AppReporting"
  },
  "ValidationScript": "SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM master.sys.databases WHERE [name] = '{{MainDB}}') THEN 1 ELSE 0 END AS BIT)"
}
```

**Each template identifies its own target database:**

```json
{
  "Name": "Main",
  "DatabaseIdentificationScript": "SELECT [name] FROM master.sys.databases WHERE [name] = '{{MainDB}}'"
}
```

Each template has its own complete folder structure -- `Tables/`, `Procedures/`, `Before Scripts/`, and so on. SchemaQuench quenches them in the order specified by `TemplateOrder`. One run, both databases updated, all in a single atomic operation from the pipeline's perspective.

**Sharing a database.** Two templates can point at the same database too -- a core template and a reporting template, say, or tables you are moving from one template to another. A table belongs to the product while any of its templates declares it there, so moving its file from one template's `Tables/` folder to another's keeps its rows, and neither template drops the other's tables or indexed views. Declare each table in one of them: two templates that declare the same table differently are refused. Moving an indexed view can rebuild it. See [Table ownership](../reference/schemaquench.md#table-ownership).

**Multi-tenant in one template.** The `DatabaseIdentificationScript` can return multiple rows. One template, one declaration, every tenant database gets the same schema. Combine with `MaxThreads` in the SchemaQuench settings file and the tenants deploy in parallel up to the configured limit.

**Schema-per-tenant.** If your tenants share one database -- each tenant owning their own schema -- a schema template fans out the same way. Add `SchemaIdentificationScript` to `Template.json` and SchemaQuench runs the full template once per returned schema, with `{{SchemaName}}` available everywhere. The pattern, the field reference, and a full walkthrough of the TenantCRM demo are in [Multi-Tenant Deployments](10-multi-tenant-deployments.md).

## Validation gates

Every SchemaQuench run has a pre-flight window before a single table is touched. That window exists to answer one question: is this the right server, in the right state, for this package? Two properties -- `ValidationScript` and `BaselineValidationScript` -- give you precise control over those gates, and they work together as a versioned handshake between your package and its deployment targets.

**Right server.** `ValidationScript` is a recommended Product-level property; omitted or blank, the check is skipped. When set, it runs first, against the server's admin connection (the platform's init database: `master`, `postgres`, or `information_schema`). If it returns a falsy value, the deployment aborts before any quench begins. This is your identity check: am I on the database server I think I am? Common patterns:

- Verify an expected database exists on the server
- Confirm a linked server or infrastructure dependency is in place
- Gate on server version or edition to prevent running an incompatible package

```sql
-- SQL Server: confirm the target database exists before touching anything
SELECT CAST(CASE WHEN EXISTS(
    SELECT 1 FROM master.sys.databases WHERE [name] = '{{MainDB}}'
) THEN 1 ELSE 0 END AS BIT)
```

```sql
-- Version gate: abort if the server is below SQL Server 2019
SELECT CAST(CASE WHEN CAST(SERVERPROPERTY('ProductMajorVersion') AS INT) >= 15
    THEN 1 ELSE 0 END AS BIT)
```

Token replacement applies -- `{{MainDB}}`, `{{ReleaseVersion}}`, any token you define in `ScriptTokens` -- so the validation script isn't hardcoded to one environment.

**Right state.** `BaselineValidationScript` is optional and runs at two levels. At the Product level, it runs after server validation but before template processing. At the Template level, it runs per database, before that database's quench. Both answer the same question: is this environment at the state this package expects?

The canonical use is anti-rollback protection. Pair `BaselineValidationScript` with `VersionStampScript`: the stamp records a version identifier after a successful deployment; the baseline checks for that identifier before the next deployment. If someone accidentally runs an older package against an already-upgraded environment, the baseline check aborts before any harm is done.

There is no built-in "previous version" token -- the package declares both versions itself, as ordinary `ScriptTokens`, and bumps them together on each release. In a `Template.json`, where both scripts run in the template's own database:

```json
{
  "ScriptTokens": {
    "ReleaseVersion": "2.1.0",
    "RequiredBaseline": "2.0.0"
  },
  "VersionStampScript": "UPDATE dbo.DeploymentInfo SET Version = '{{ReleaseVersion}}'",
  "BaselineValidationScript": "SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.DeploymentInfo WHERE Version = '{{RequiredBaseline}}') THEN 1 ELSE 0 END AS BIT)"
}
```

> **Multi-platform note:** The examples above are T-SQL. The scripts return one scalar that SchemaQuench reads as true or false, so on PostgreSQL write `SELECT EXISTS(...)` (a boolean) and gate the version with `current_setting('server_version_num')::int >= 150000`; on MySQL and MariaDB `SELECT EXISTS(...)` returns `1` or `0`, and the version gate reads `VERSION()` or `@@version`. The identity check uses each engine's catalog: `pg_database` on PostgreSQL, `information_schema.schemata` on MySQL and MariaDB.

**Version floor.** `MinimumVersion` is the declarative companion -- set it in `Product.json` and SchemaQuench enforces a hard engine version floor before running anything. Use it for the unconditional floor ("this package requires PostgreSQL 15 or later"); write `ValidationScript` logic for conditional gates or checks that need to read server state.

For the full property reference -- Product vs. Template scope, return type requirements, token availability, and worked examples across all four platforms -- see [Schema Packages](../reference/schema-packages.md) and [SchemaQuench](../reference/schemaquench.md).

## Secondary server support (SQL Server)

For SQL Server deployments targeting Availability Groups, SchemaQuench can quench to a primary replica plus one or more secondaries in parallel. Configure the secondary list on the target connection:

```json
{
  "Target": {
    "Server": "primary-replica",
    "SecondaryServers": "secondary-1,secondary-2"
  }
}
```

Then declare per-folder routing on your product-level folders:

```json
{
  "ScriptFolders": [
    { "FolderPath": "Before Product",       "QuenchSlot": "Before", "ServerToQuench": "Both" },
    { "FolderPath": "Linked Server Setup",  "QuenchSlot": "Before", "ServerToQuench": "Primary" },
    { "FolderPath": "Local Cache Build",    "QuenchSlot": "After",  "ServerToQuench": "Secondary" }
  ]
}
```

`ServerToQuench` accepts `Primary`, `Secondary`, or `Both`. SchemaQuench runs each folder's scripts against exactly the servers you specified, in parallel across the replica set. See [Schema Packages -- Secondary Servers](../reference/schema-packages.md#secondary-servers) for the full mechanics.

## FK-aware data delivery with DataTongs

Lookup tables, seed data, the whole library of reference rows every environment needs -- they're a schema-management problem as much as the tables themselves. SchemaSmith treats reference data the same way it treats structure: declare the state, let the tool do the rest. DataTongs extracts your data, writes it alongside the table JSON, and SchemaQuench delivers it in foreign-key order. You don't write merge scripts. You don't sort the load order. You declare.

**The declarative loop:**

1. Run **DataTongs** with `--ConfigureDataDelivery` against your source database. For every table listed, DataTongs writes a `.tabledata` file (raw JSON rows) and updates the table's JSON with a `DataDelivery` block -- `ContentFile`, `MergeType`, `MatchColumns`.
2. Commit the `.tabledata` files and the updated table JSONs.
3. Run **SchemaQuench**. It discovers every `DataDelivery` block, orders the tables by foreign-key dependencies, and merges the data using the platform's preferred idiom.

**Example DataTongs configuration:**

```json
{
  "Source": {
    "Platform": "SqlServer",
    "Server": "production-server",
    "Database": "AppMain"
  },
  "ContentPath": "./Templates/Main/data",
  "ScriptPath":  "./Templates/Main/Table Data",
  "ShouldCast": {
    "ConfigureDataDelivery": true,
    "MergeUpdate": true,
    "MergeDelete": true,
    "DisableTriggers": false
  },
  "Tables": [
    { "Name": "dbo.Countries" },
    { "Name": "dbo.StatusCodes" },
    { "Name": "dbo.PermissionTypes", "KeyColumns": "PermissionTypeID", "Filter": "IsActive = 1" }
  ]
}
```

After this runs, each configured table's JSON gains a block like:

```json
"DataDelivery": {
  "ContentFile": "data/dbo.PermissionTypes.tabledata",
  "MergeType": "Insert/Update/Delete",
  "MatchColumns": "[PermissionTypeID]",
  "MergeFilter": "IsActive = 1"
}
```

No hand-written merge script. Reference data is part of the table definition now.

### Two-pass FK-aware delivery

Foreign keys turn data loading into a graph problem. SchemaQuench solves it automatically. The pass sequence:

- **Pass 1** -- Tables whose required (NOT NULL) foreign keys point to already-loaded tables are merged first. Rows with nullable FK columns pointing to tables still waiting their turn get inserted with those columns NULL. The merge doesn't block on a constraint that references a row that doesn't exist yet.
- **Pass 2** -- Once every pass-1 table has delivered, each deferred table gets its real values back-filled. An `Insert` delivery fills only the rows it just added.

```
  Delivering dbo.Employee (pass 1 - deferred columns as NULL)
  Delivering dbo.Department (pass 1)
  Delivering dbo.Employee (pass 2 - updating deferred FK columns)
```

Self-referential tables, cross-table cycles broken by nullable columns, complex relational graphs -- all handled declaratively.

### Gating deliveries by environment

The `DataDelivery` block on a table doesn't have to be a single object. Make it an array and each entry becomes an independently-gated delivery, evaluated with the same `ShouldApplyExpression` you already know from components -- with one twist: **every** delivery whose gate passes applies, not just the first match. That covers three shapes teams reach for:

- Seed or test rows that only merge into dev/test databases.
- A rich dataset in dev and a lean reference set in production, one table, two mutually-exclusive gates.
- Several deliveries with disjoint `MergeFilter`s that each own a slice of the table, all applying together as additive patch slices.

```json
"DataDelivery": [
  {
    "ContentFile": "data/dbo.PermissionTypes.core.tabledata",
    "MergeType": "Insert/Update/Delete",
    "MatchColumns": "[PermissionTypeID]",
    "MergeFilter": "Category = 'Core'",
    "ShouldApplyExpression": "DB_NAME() = 'AppMain'",
    "VariantName": "Core permission types"
  },
  {
    "ContentFile": "data/dbo.PermissionTypes.regional.tabledata",
    "MergeType": "Insert/Update/Delete",
    "MatchColumns": "[PermissionTypeID]",
    "MergeFilter": "Category = 'Regional'",
    "ShouldApplyExpression": "DB_NAME() = 'AppMain'",
    "VariantName": "Regional permission types"
  }
]
```

Both deliveries share a gate, so on `AppMain` both apply -- but each is scoped to its own `Category` slice by `MergeFilter`, so neither delivery's delete pass touches the other's rows. Skip that discipline and you've got a foot-gun: two `Insert/Update/Delete` deliveries without disjoint filters will delete each other's data on every quench. See [Schema Packages -- Multiple Deliveries](../reference/table-json.md#multiple-deliveries) for the full pattern, the delete-overlap warning, and gate examples across all four engines.

### Hand-written scripts still welcome

Sometimes you need procedural control: conditional seeds, one-off data rebuilds, multi-step migrations. Those still work -- drop SQL files into a `TableData`-slot folder (the default `Table Data/` folder works, or declare your own) and they run right after the declarative delivery step. Use whichever style fits the problem.

**The golden source pattern:** Extract from production (the source of truth), commit the generated artifacts to your repository, and quench to every other environment via SchemaQuench. Reference data changes travel through the same review flow as structural changes. No more "staging has stale lookup data" surprises.

For the full DataTongs configuration reference -- key column detection, filter semantics, per-platform type handling, `--ConfigureDataDelivery` mechanics -- see [DataTongs Reference](../reference/datatongs.md). For the `DataDelivery` JSON schema, see [Schema Packages -- DataDelivery](../reference/table-json.md#datadelivery).

## Emergency patch with SchemaShears

You have a production incident. Two stored procedures need to go out now -- not the full release, not the whole product, just those two procedures. SchemaShears builds exactly that patch.

### The one-liner manifest

Generate your manifest from the commit range that holds the fix:

```bash
git diff --name-only --diff-filter=d --relative=MyProduct/ <before-sha> <after-sha> > patch.manifest
```

This produces a list of every file changed or added between those two commits inside the product folder, each relative to the product root the manifest is read against -- exactly what belongs in the patch. `--diff-filter=d` leaves out deleted files, which a manifest cannot name. No hand-editing a file list; the VCS tells you what changed.

### Build the patch

```bash
SchemaShears --Source:./MyProduct --Manifest:./patch.manifest --Output:./MyProduct-patch
```

SchemaShears reads the manifest, pulls in the scaffolding (`Product.json` plus the relevant `Template.json` files), and writes the patch package to `./MyProduct-patch`. A `patch-build-report.txt` in the output root lists every included file and why it was included.

### Verify before deploying

```bash
SchemaQuench --SchemaPackagePath=./MyProduct-patch --WhatIf
```

The WhatIf output shows exactly which objects the patch will touch. Review it against your intent: if the manifest was complete, only the objects you chose will appear. If something unexpected shows up -- or something expected is missing -- adjust the manifest and rebuild.

### Deploy

Once verified against a non-production target, deploy to production:

```bash
SchemaQuench --SchemaPackagePath=./MyProduct-patch
```

The patch updates only the objects it includes. Every other object in the target database -- tables, procedures, indexes, anything not in the patch -- is left untouched, except that a template's indexed or materialized views must all be in the patch or none of them ([why](../reference/schemashears.md#default-behavior)). Drop suppression is baked into the emitted `Product.json` by SchemaShears: absent objects are preserved, not reconciled away.

For the full SchemaShears reference -- manifest format, always-include file, `--AllowDrops`, drop suppression details -- see [SchemaShears Reference](../reference/schemashears.md).

## Resuming a failed deployment

Long-running deployments fail. A 90-minute production quench hits a transient deadlock at minute 75, or the migration script at stage 12 of 18 trips on unexpected data. Without checkpointing, the recovery is brutal: start over from zero, re-run every step you already applied, hope the interrupted state is self-consistent.

SchemaQuench writes checkpoints as it goes. Every completed step (modified tables, indexes, FK-aware data delivery, foreign keys, materialized or indexed view rebuilds, and the rest) and every completed migration script gets recorded to disk. Re-run with `--ResumeQuench` and everything already recorded is skipped:

```bash
SchemaQuench --ResumeQuench
```

The next run picks up where the last one stopped -- minutes of work instead of hours. On a clean success the checkpoint files are deleted automatically; on a failure they're preserved for the next resume. Point the checkpoint directory somewhere durable if you need them to survive a container restart or agent rotation:

```bash
SchemaQuench --ResumeQuench --CheckpointDirectory:/var/schemasmith/checkpoints
```

For the checkpoint scopes, the full step list, and the practical guidance on when to opt in, see [SchemaQuench -- Checkpoint and Resume](../reference/schemaquench.md#checkpoint-and-resume).

## Custom script folders

The default folder set is a strong starting point, but your team's deployment lifecycle might not match it exactly. Maybe you want a folder called `Permissions` that runs in the `After` slot. Maybe you want to split `Procedures` into `Procedures/Public` and `Procedures/Internal` for code review purposes. Maybe you need a brand-new custom slot for your datafix pipeline.

Declare your own folder layout via `ScriptFolders` in `Template.json`:

```json
{
  "Name": "MyTemplate",
  "DatabaseIdentificationScript": "...",
  "ScriptFolders": [
    { "FolderPath": "Before Scripts",    "QuenchSlot": "Before" },
    { "FolderPath": "Schemas",           "QuenchSlot": "Objects", "ObjectType": "Schemas" },
    { "FolderPath": "Functions",         "QuenchSlot": "Objects", "ObjectType": "Functions" },
    { "FolderPath": "Views",             "QuenchSlot": "Objects", "ObjectType": "Views" },
    { "FolderPath": "Procedures/Public", "QuenchSlot": "Objects", "ObjectType": "Procedures" },
    { "FolderPath": "Procedures/Internal", "QuenchSlot": "Objects", "ObjectType": "Procedures" },
    { "FolderPath": "Triggers",          "QuenchSlot": "AfterTablesObjects", "ObjectType": "Triggers" },
    { "FolderPath": "Table Data",        "QuenchSlot": "TableData" },
    { "FolderPath": "Permissions",       "QuenchSlot": "After" },
    { "FolderPath": "After Scripts",     "QuenchSlot": "After" }
  ]
}
```

When you declare a `ScriptFolders` array, it fully replaces the platform default set -- so include every folder you want active. This is a full replacement, not a merge, which means you're always in control of exactly which folders run.

### Organizing subfolders

When a package grows beyond a handful of objects, flat script folders become hard to navigate. SchemaQuench discovers scripts recursively -- all `.sql` files in a folder and every subfolder underneath it, sorted alphabetically by full path -- so you can group related objects without changing their deployment behavior.

```
Procedures/
  Reporting/
    dbo.GetMonthlyRevenue.sql
    dbo.GetQuarterlyReport.sql
  Core/
    dbo.ProcessOrder.sql
    dbo.ValidateCustomer.sql
```

The alphabetical-by-full-path sort determines execution order, so `Core/` scripts run before `Reporting/` scripts. Name your folders and files to make the order legible -- a prefix convention (`01-Core/`, `02-Reporting/`) makes intent obvious at a glance.

Table and view JSON follows the same rule. Files in `Tables/Analytics/Orders.json` and `Tables/Transactional/Customers.json` are both discovered and loaded; the subfolder is purely organizational.

**Layout round-trips.** When you re-extract a table, SchemaTongs looks up the object's existing file path in its index and writes back to that same location. Your subfolder organization survives the extraction cycle intact.

> **Note:** If the same filename appears in more than one subfolder -- for example, `Reporting/dbo.GetReport.sql` and `Archive/dbo.GetReport.sql` -- SchemaTongs logs a warning and writes to the base folder instead of an ambiguous location. Keep object filenames unique across subfolders to avoid this.

## Script folder execution order

SchemaQuench quenches scripts in a precise order. Understanding the execution slots lets you place scripts exactly where they need to run in the deployment lifecycle. The full sequence, from first to last:

| Order | Slot | What runs |
|---|---|---|
| 1 | Product `Before` | Cross-database setup, linked servers, server-level migrations -- on the server connection, before any template |
| 2 | Template `Setup` | Database settings the template relies on (CDC, Change Tracking, database options) -- after the helpers and the baseline check, before the first object, on every deploy |
| 3 | Template `Objects` (first pass) | Programmable objects with dependency retry (schemas, types, functions, views, procedures); PostgreSQL domain and enum types and PostgreSQL / MariaDB sequences deploy right after, ahead of the tables that use them |
| 4 | _(new tables / columns)_ | New tables and columns created from table JSON, then a second `Objects` pass for scripts that needed them |
| 5 | Template `Before` | Pre-modification migration scripts |
| 6 | _(table modification)_ | Existing tables altered to match JSON; tables removed from the product dropped. A changed key or constraint keeps its old form until step 9 or 13 |
| 7 | Template `AfterTablesObjects` (first pass) | Triggers, DDL triggers, rules -- dependency retry, against the final table structure |
| 8 | Template `BetweenTablesAndKeys` | Runs after table structure is final but before indexes, constraints and foreign keys |
| 9 | _(indexes and constraints)_ | Missing indexes, checks, defaults, statistics; changed keys, unique indexes and checks replaced; SQL Server table features (CDC, Change Tracking, FILESTREAM) |
| 10 | Template `AfterTablesScripts` | Runs after structure, indexes and constraints are in place |
| 11 | `Objects` / `AfterTablesObjects` (final pass) | Any script not yet applied, including the ones that use query tokens |
| 12 | Template `TableData` | Declarative `DataDelivery` merges first, then the hand-written data scripts |
| 13 | _(foreign keys)_ | Foreign key constraints applied after all data is in place |
| 14 | _(indexed / materialized views, events)_ | SQL Server indexed views, PostgreSQL materialized views, MySQL and MariaDB scheduled events |
| 15 | Template `After` | Post-migration final scripts |
| 16 | Product `After` | Cross-database post-migration -- skipped, with the product version stamp, when any template failed |

This is the one copy of the slot order in the guide; [Core Concepts](03-core-concepts.md#the-deployment-model) and [Edge Cases](11-edge-cases.md#the-four-migration-slots) point here. The step-by-step engine sequence behind it, including the per-platform modular procedures, is [Database Quench Sequence](../reference/schemaquench.md#database-quench-sequence) in the reference.

**Why Setup exists:** Some scripts have to run before any object does -- a database option a view assumes, CDC switched on before the tables that use it. `Setup` runs ahead of everything else in the template, and on every deploy, so each script should check before it changes anything. See [The Setup slot](../reference/schemaquench.md#the-setup-slot).

**Why BetweenTablesAndKeys exists:** When you split a table or restructure foreign keys, you need a window after the new tables are created but before SchemaSmith tries to create the indexes, constraints and foreign keys. This slot gives you that window to move data into the new structure so the constraints succeed. A key or constraint the package *changes* still has its old form here, so a script that writes rows the old form refuses drops it first; see [Moving rows the old key refuses](../reference/schemaquench.md#moving-rows-the-old-key-refuses).

**Why AfterTablesScripts exists:** Sometimes you need to run scripts after indexes and constraints are in place. Data backfills that must satisfy a new constraint go here. Triggers are already deployed by this point (step 7), so a backfill that must not fire them disables them itself for the duration, or runs in `BetweenTablesAndKeys` before the constraints exist.

## Logins and grants

SchemaSmith declares the schema. It does not declare who may use it: logins, users, roles and grants carry credentials and differ from one environment to the next, so no JSON file models them and SchemaTongs does not extract them. That does not mean they live outside the package. Three script slots that run on every deploy keep them in source control beside the tables they protect, on SQL Server, PostgreSQL, MySQL and MariaDB alike.

| What | Scope | Where it goes |
|---|---|---|
| Logins, server roles, role membership | The server | A product folder in the `Before` slot |
| Database users, database roles, grants on a schema or a database | Each database | A template folder in the `Setup` slot |
| A grant on one procedure or function | Each database | Template `After Scripts`, in a file whose name ends in `[ALWAYS]` |

**Server principals.** Product `Before` scripts run on the server, before any template, on every deploy. Declare a folder for them in `Product.json`:

```json
"ScriptFolders": [
  { "FolderPath": "Server Principals", "QuenchSlot": "Before" }
]
```

**Database principals.** Template `Setup` scripts run in each database on every deploy, after SchemaSmith's helpers are in place and before the first object. A grant on a whole schema or database works here because it does not need the tables to exist yet. Declare the folder in `Template.json`:

```json
{ "FolderPath": "Database Principals", "QuenchSlot": "Setup" }
```

**Routine grants.** A grant on one procedure needs the procedure, so it goes in `After Scripts`, which run once the objects exist. `After` scripts are run-once migrations, so end the file name with `[ALWAYS]` to run it on every deploy: `01 Grants on routines [ALWAYS].sql`. The marker counts only as the last thing before `.sql`; a file named `[ALWAYS] 01 Grants.sql` runs once and is skipped after that, and `--Validate` warns about it (`SS-ALW-001`).

Every script checks before it creates, because it runs every time. On SQL Server the database script looks like this:

```sql
IF NOT EXISTS (SELECT * FROM sys.database_principals WHERE [name] = N'shop_app')
    CREATE USER [shop_app] FOR LOGIN [shop_app];

IF NOT EXISTS (SELECT * FROM sys.database_principals WHERE [name] = N'shop_reader' AND [type] = 'R')
    CREATE ROLE [shop_reader];

-- A schema-scope grant covers tables that do not exist yet, so it can run before the objects.
GRANT SELECT ON SCHEMA::[dbo] TO [shop_reader];
```

A deploy that finds everything in place changes nothing. A deploy that finds a grant missing -- someone revoked it by hand -- puts it back.

The same three slots work on every engine; what goes in the scripts differs:

| | SQL Server | PostgreSQL | MySQL | MariaDB |
|---|---|---|---|---|
| The login | `CREATE LOGIN` | `CREATE ROLE ... LOGIN` | `CREATE USER IF NOT EXISTS` | `CREATE USER IF NOT EXISTS` |
| A reader role | A database role, created in the `Setup` script | A server-wide role, created in the `Before` script | A server-wide role, created in the `Before` script | A server-wide role, created in the `Before` script |
| Turning the role on at login | Always on | Always on | `SET DEFAULT ROLE ... TO` | `SET DEFAULT ROLE ... FOR` |
| Read access before the tables exist | `GRANT SELECT ON SCHEMA::` | `ALTER DEFAULT PRIVILEGES ... GRANT SELECT ON TABLES` | `GRANT SELECT ON <database>.*` | `GRANT SELECT ON <database>.*` |

> **PostgreSQL:** a new function is executable by everyone. Where a function is for one role only, the `[ALWAYS]` script revokes `EXECUTE` from `PUBLIC` before it grants.

> **MySQL and MariaDB:** `GRANT` takes no expression, so a script that must name the current database builds the statement from `DATABASE()` and runs it as a prepared statement. Roles need MySQL 8.0 or later; on MySQL 5.7 grant to the user directly.

**The password.** Keep it out of the package. Declare a token with an empty value in `Product.json` (`"ScriptTokens": { "AppLoginPassword": "" }`), use `{{AppLoginPassword}}` in the script that creates the login, and supply the value from the environment on the run that needs it:

```bash
SmithySettings_ScriptTokens__AppLoginPassword='<a strong password>' SchemaQuench
```

A token whose name contains `Password` is masked in the logs. Once the login exists the scripts no longer read the token, so later deploys run without it. To stop a first deploy that forgot it, make the product's `BaselineValidationScript` ask "does the login exist, or is the password set?" -- the run then stops before any script, with `Invalid baseline for this release` and the name of the product whose check refused it.

> **Warning:** `--WriteDebugSql` writes each script as it was run, with the password in it. Leave it off on a run that sets the password, or delete the files it writes.

What the pattern does not do:

- **It only adds.** Delete a `GRANT` line and the grant stays on every server it reached. To take a right away, add the `REVOKE` (or `DROP USER`, `DROP ROLE`) to the script, guarded so it can run again.
- **No password changes.** The script creates the login once and never touches it again. Rotate passwords with your secret store's own process.
- **Drift does not see it.** `--Drift` compares what the package declares, and principals are not declared, so a revoked grant is not drift. The next deploy is what puts it back.

**Rebuilds keep grants.** One part SchemaSmith does handle for you: when a deploy has to replace an object -- a rebuilt table, a re-created view or routine -- it captures the permissions on it first and puts them back afterwards. See [Preserved Permissions](../reference/schemaquench.md#preserved-permissions).

The repository has this pattern as a runnable package for each engine, with the revoke-and-redeploy walk-through, under `Demos/Principals`. The slots themselves are in [Script folder execution order](#script-folder-execution-order) and [The Setup slot](../reference/schemaquench.md#the-setup-slot).

## Large tables and online changes

An index rebuilt or a column changed on a large table can hold a lock for the whole operation. `OnlineApply` (an environment setting, with a per-table override in the table's JSON) asks SchemaQuench to use the engine's online form where one exists, so readers and writers keep going while the change lands. What each engine can do online, what falls back to an offline change, and the `OnlineApplyMaxDuration` companion are in [OnlineApply](../reference/configuration.md#onlineapply).

**Alongside online tools.** Some changes the engine cannot make without blocking, and many MySQL teams already hand those to `pt-online-schema-change`. The two work together because SchemaSmith compares state, not history: it does not care which tool made a change, only whether the table matches the package. Declare the change in the table's JSON, run SchemaQuench under `--WhatIf` to see the `ALTER TABLE` it would run, give that clause to the online tool, and deploy again -- SchemaQuench finds the table already matching and has nothing to alter. The package stays the record of what the table should be; the online tool is how one heavy change got there. `Demos/MySQL-PtOsc-Coexistence` walks it through on a table of 2.5 million rows.

## Multiple products in one database

Two products can share a database as long as each owns its own tables: SchemaSmith records which product a table belongs to, adopts unowned tables on first deploy, and refuses to alter or drop a table another product owns. The drop settings -- `DropTablesRemovedFromProduct`, `DropUnknownIndexes` and the rest -- are scoped by that ownership. See [Table ownership](../reference/schemaquench.md#table-ownership).

---

Tokens, custom properties, `ShouldApplyExpression`, multi-database products, secondary servers, DataTongs, custom script folders, execution slots. That's the toolkit for 95% of what you'll encounter -- and all of it ships in the box. When one tenant per database isn't the right shape, the next chapter shows how a single template can fan out across schemas inside one database. [Multi-Tenant Deployments](10-multi-tenant-deployments.md)
