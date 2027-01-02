# Glossary

Applies to: SchemaQuench, SchemaTongs, DataTongs, SchemaShears -- SQL Server, PostgreSQL, MySQL, and MariaDB.

---

SchemaSmith borrows a few words from the blacksmith's shop and coins a few of its own. This page defines each one in a sentence or two and points at the page that covers it in full. Every term here is one the tools, their settings or their logs actually use.

Terms are in alphabetical order. A term in `code font` is a setting, switch or property you type exactly as shown.

## A

**`[ALWAYS]`** -- A file-name suffix for migration scripts. A script whose name ends in `[ALWAYS]`, in uppercase and just before `.sql`, runs on every deployment and is never recorded as run. See [The [ALWAYS] suffix](schemaquench.md#the-always-suffix).

**Advanced token tag** -- A prefix on a script token's value, such as `<*File*>` or `<*Query*>`, that makes SchemaSmith compute the value at deployment time from a file, a query or a table's JSON. See [Advanced Token Tags](script-tokens.md#advanced-token-tags).

**Always-include file** -- A SchemaShears input that lists files or directories to copy into every patch package, whatever the manifest contains. See [Always-Include File](schemashears.md#always-include-file).

**Automatic token** -- A script token SchemaSmith defines for you, such as `{{ProductName}}`, `{{TemplateName}}` and `{{TableSchema}}`. See [Automatic Tokens](script-tokens.md#automatic-tokens).

## B

**Band** -- In SchemaSmith's own test suite, a pinned engine version at a point where the tools' behaviour changes. Bands are tested alongside each engine's floor. See [Floors and bands](how-we-test.md#floors-and-bands).

**Baseline validation** -- An optional script (`BaselineValidationScript`, on the product or on a template) that must return true before the deployment goes on. It answers "is this environment at the state this release expects?" See [Settings intent](schema-packages.md#settings-intent).

## C

**Cast** -- To extract a live database into a schema package. SchemaTongs casts: its log lines read `Casting Table Structures`, and its `ShouldCast` flags choose which object types come out. See the [SchemaTongs Reference](schematongs.md).

**Checkpoint** -- A file SchemaQuench writes during a deployment, recording each completed step and script for one database. `--ResumeQuench` reads it so a re-run after a failure skips what already completed; a run that finishes cleanly deletes it. See [Checkpoint and Resume](schemaquench.md#checkpoint-and-resume).

**Custom property** -- Your own metadata attached to an object in a schema package, held in that object's `Extensions` property. SchemaSmith does not interpret it; it survives re-extraction and becomes a token in the expression fields of the file that declares it. See [Custom Properties](custom-properties.md).

**Custom script folder** -- A folder you declare in a template's `ScriptFolders` array, together with the quench slot it runs in. Declaring the array replaces the platform's default folders, so it must list every folder you want loaded. See [Custom Script Folders](schema-packages.md#custom-script-folders).

## D

**Data delivery** -- Reference data declared rather than scripted. A `DataDelivery` block in a table's JSON names the rows and the merge behaviour (`MergeType`), and SchemaQuench merges them in foreign-key order. See [Table Data Delivery](schemaquench.md#table-data-delivery).

**Datafix** -- A deployment of a deliberately partial package, usually a few migration scripts that correct one production issue. It runs under the datafix profile: `KindleTheForge`, `UpdateTables`, `DropTablesRemovedFromProduct` and `TrackRunOnceMigrations` all set to `false`. Also written "data fix". See [Partial-Package Deployments](schemaquench.md#partial-package-deployments-data-fixes).

**DataTongs** -- The tool that extracts table data from a live database and writes one synchronization script per table, ready for a package's `Table Data` folder. See the [DataTongs Reference](datatongs.md).

**Declared object** -- An object defined as a `.json` file, which SchemaQuench compares with the database on every deploy and converges when the two differ. Tables are declared; so are sequences, PostgreSQL domain and enum types, MySQL and MariaDB scheduled events, SQL Server indexed views and PostgreSQL materialized views when you give them a JSON file. See [Declared and Scripted Objects](declared-objects.md#declared-and-scripted-objects).

**Dependency retry loop** -- How SchemaQuench runs object scripts and table-data scripts. Every pending script is attempted, and the ones that failed are tried again for as long as the last round made progress, so file names need no dependency order. See [Dependency Retry Loop](schemaquench.md#dependency-retry-loop).

**Deployment record** -- A row SchemaQuench writes to the target's `DeploymentHistory` table for each template it deploys to a database: when, from which package, by whom and how it ended. See [Deployment Record](schemaquench.md#deployment-record).

**Deployment summary** -- The `SchemaQuench - Summary.json` and `SchemaQuench - Summary.md` pair that every quench writes, listing each target, its timings, its failures and the objects that changed. See the [Deployment Summary Report](deployment-summary-report.md).

**Destructive change** -- A change that removes data, such as dropping a table or a column the package no longer declares, or a row-level security policy on PostgreSQL. `Target:DestructiveChangePolicy` decides whether a deploy allows it, warns about it (the default) or refuses it. See [DestructiveChangePolicy](configuration.md#destructivechangepolicy).

**Downgrade** -- What happens when a package declares a feature the target's engine version cannot support. Under the default `Target:UnsupportedFeaturePolicy` of `warn`, the object is deployed without that feature, the deployment summary lists it and the run exits `1`; under `fail` the run stops. The docs also say "degrade". See [Version-adaptive code generation](engine-compatibility.md#version-adaptive-code-generation).

**Drift** -- A difference between a target database and its package. `SchemaQuench --Drift` counts only what a deploy with the same settings would change, changes nothing itself, and exits `5` when it finds any. See [Drift Checks](schemaquench.md#drift-checks).

**Drop by absence** -- Dropping an object because the package no longer declares it. Each object type has its own `Drop…RemovedFromProduct` flag, and a table is a candidate only when this product owns it. See [Table Ownership](schemaquench.md#table-ownership).

**Drop cascade** -- The rule for combining one drop flag declared at several levels: the environment's settings, `Product.json`, `Template.json` and, for table-scoped flags, the table file. A `false` at any level turns the drop off for everything beneath it, and no lower level can turn it back on. See [Drop cascade](schema-packages.md#drop-cascade).

**Drop suppression** -- The drop flags SchemaShears writes as `false` into a patch package's `Product.json`, so that objects the patch leaves out stay on the target. See [Drop Suppression](schemashears.md#drop-suppression).

## E

**`Extensions`** -- The one JSON property that carries custom properties on a package object. See [The Extensions Carrier](custom-properties.md#the-extensions-carrier).

## F

**Floor** -- The oldest engine version SchemaSmith supports: SQL Server 2008, PostgreSQL 12, MySQL 5.7.16 on the 5.7 line and 8.0.11 on the 8.0 line, and MariaDB 10.2.13. A server below its floor is refused before any work begins. See [Supported engine range](engine-compatibility.md#supported-engine-range).

**Forge** -- The docs' word for SchemaSmith at work, as in "the forge figures out the route". In the product it appears in `KindleTheForge`, the step that installs the helper objects. See [KindleTheForge](schemaquench.md#kindletheforge).

## G

**Gate** -- A condition checked before something runs. Most often it is a `ShouldApplyExpression` evaluated against the target; the word also covers the read-only pre-flight checks. See [When each gate is evaluated](schemaquench.md#when-each-gate-is-evaluated).

## H

**Helper objects** -- The procedures, functions and tables SchemaSmith keeps in each database it works with. They live in a schema named `SchemaSmith` on SQL Server and PostgreSQL, and carry a `SchemaSmith_` prefix on MySQL and MariaDB. See [What SchemaSmith Installs](schemaquench.md#what-schemasmith-installs-in-your-database).

## I

**Idempotent** -- Safe to run again with the same result. Product scripts and `[ALWAYS]` scripts run on every deployment, so they must be written this way; `RunScriptsTwice` is the setting that tests it. See [RunScriptsTwice](schemaquench.md#runscriptstwice).

**Index-only template** -- A template with `IndexOnlyTableQuenches` set to `true`. It manages only the indexes, statistics, and XML and full-text indexes of its tables, and skips table creation, column changes and foreign keys. See [Template.json](schema-packages.md#templatejson).

**Initialize template** -- A pattern rather than a feature: a first template in `TemplateOrder` whose scripts create the product's database when it does not exist yet. See [The Initialize template pattern](../guide/04-defining-your-schema.md#the-initialize-template-pattern).

## K

**Kindle** -- To install or refresh SchemaSmith's helper objects in a database; the log line reads `Kindling the forge`. It runs near the start of every work unit and returns after one read when the kindle stamp shows the helpers are current. See [KindleTheForge](schemaquench.md#kindletheforge).

**Kindle stamp** -- A one-row helper table, `KindleStamp`, holding a hash of the helper scripts as installed. Kindling compares it with the running tool to decide whether there is anything to do. See [What SchemaSmith Installs](schemaquench.md#what-schemasmith-installs-in-your-database).

## M

**Manifest** -- The plain-text list of package files, one path per line, that tells SchemaShears what belongs in a patch package. See [Manifest Format](schemashears.md#manifest-format).

**Migration script** -- A hand-written SQL script in one of the four tracked slots: `Before`, `BetweenTablesAndKeys`, `AfterTablesScripts` or `After`. It runs once per target and is then recorded in `CompletedMigrationScripts`. See [Migration Script Tracking](schemaquench.md#migration-script-tracking).

**`MinimumVersion`** -- An optional `Product.json` property that raises the version floor for one product. If any target is below it, the run stops before anything is deployed. See [MinimumVersion pre-flight gate](engine-compatibility.md#minimumversion-pre-flight-gate).

## O

**Object script** -- A `.sql` file that creates a view, function, procedure, trigger or other programmable object. SchemaQuench deploys it as written, through the dependency retry loop. See [Schema packages](../guide/03-core-concepts.md#schema-packages).

**`OldName`** -- A property on a table or column that marks a rename, so SchemaQuench renames the object instead of treating it as a drop and an add. See [Renames with OldName](table-json.md#renames-with-oldname).

**`OnlineApply`** -- A setting (`Off`, `Prefer` or `Require`) that lets a deploy use the engine's lower-lock forms of index and column changes. See [OnlineApply](configuration.md#onlineapply).

**Orphan** -- In SchemaTongs, a file in the package that the latest extraction did not write, usually because its object was dropped or renamed in the database. `OrphanHandling:Mode` decides whether orphans are only reported, get cleanup scripts, or are deleted. See [Orphan Detection](schematongs.md#orphan-detection).

**Ownership** -- The mark SchemaSmith records for each table and index a product deploys. Drops by absence read it, and a deploy is refused when a table the package declares is owned by another product. See [Table Ownership](schemaquench.md#table-ownership).

## P

**Patch package** -- A subset of a full product that SchemaShears builds from a manifest. It is a valid schema package that updates only the objects it carries. See the [SchemaShears Reference](schemashears.md).

**Platform** -- The engine a product targets, set by `Platform` in `Product.json`: `SqlServer`, `PostgreSQL`, `MySQL` or `MariaDb`. A package targets exactly one. See [Product.json](schema-packages.md#productjson).

**Pre-flight** -- The checks that run before, or instead of, a deployment: the engine-version check on every run, and the `--Validate`, `--TestConnection` and `--PreviewTargets` switches. See [The pre-flight gate family](validate.md#the-pre-flight-gate-family).

**`PreventDrop`** -- A per-table flag that stops the table being dropped by absence, even after it leaves the package, because the marker is stored in the database. As an environment setting, it withholds every drop by absence for the run. See [PreventDrop](configuration.md#preventdrop).

**Product** -- The deployable unit, and the top-level container of a schema package, defined by `Product.json` at the package root. It names the platform, the template order and the product-level script tokens. See [Products and Templates](../guide/03-core-concepts.md#products-and-templates).

## Q

**Quench** -- To deploy a schema package to a target. SchemaQuench reads the declared state, compares it with the live database and applies only the changes needed. See [Deployment Execution Flow](schemaquench.md#deployment-execution-flow).

**Quench slot** -- The point in the deployment sequence a script folder is assigned to. A template has eight (`Setup`, `Before`, `Objects`, `BetweenTablesAndKeys`, `AfterTablesScripts`, `AfterTablesObjects`, `TableData`, `After`) and a product has two (`Before`, `After`). See [Quench Slots](schemaquench.md#quench-slots).

**Query token** -- A script token whose value starts with `<*Query*>` or `<*QueryFile*>`. SchemaQuench runs the query against the deployment target and substitutes the result. See [Advanced Token Tags](script-tokens.md#advanced-token-tags).

## R

**Rebuild** -- Replacing a table with a fresh copy -- build it, copy the rows across, swap it in -- instead of altering it in place. It happens only under a declared `RebuildPolicy`, which is off by default. See [RebuildPolicy](configuration.md#rebuildpolicy).

**Recyclebin** -- An optional pair of stored procedures, `CustomTableDrop` and `CustomTableRestore`, that you install in a target database. With them in place, a table removed from the product is moved aside for a retention window instead of being dropped, and restored if it returns to the product. It covers tables, never columns. See [Recyclebin](recyclebin.md).

**Reference data** -- Lookup tables, configuration rows and seed data that should travel with the schema. DataTongs extracts it; data delivery or `Table Data` scripts deploy it. See the [DataTongs Reference](datatongs.md).

**Regular template** -- A template that runs once for each database its `DatabaseIdentificationScript` returns. See [Products and Templates](../guide/03-core-concepts.md#products-and-templates).

**Run-once** -- How migration scripts are tracked. Each is recorded in `CompletedMigrationScripts` when it succeeds and skipped on later deployments. See [Migration Script Tracking](schemaquench.md#migration-script-tracking).

## S

**Schema package** -- The folder structure, or a ZIP of it, that holds a product's whole definition: `Product.json`, its templates, table JSON and SQL scripts. See the [Schema Packages Reference](schema-packages.md).

**Schema template** -- A template with a `SchemaIdentificationScript`. It runs once for each schema the script returns inside each database, with the schema's name available as `{{SchemaName}}`. SQL Server and PostgreSQL only. See [Schema Templates](schema-packages.md#schema-templates).

**SchemaQuench** -- The deployment tool. It compares a schema package with each target and applies the difference; WhatIf, drift checks and `--Validate` are modes of the same binary. See the [SchemaQuench Reference](schemaquench.md).

**SchemaShears** -- The patch builder. It carves a patch package out of a full product, using a manifest. See the [SchemaShears Reference](schemashears.md).

**SchemaTongs** -- The schema extraction tool. It casts a live database into a schema package: tables as JSON, programmable objects as SQL files. See the [SchemaTongs Reference](schematongs.md).

**Script folder** -- A folder of `.sql` files in a product or template, assigned to a quench slot. Each platform has a default set. See [Default Folders](schema-packages.md#default-folders).

**Script stamp** -- Two hashes SchemaQuench stores after an object script applies: one of the script's text, one of the engine's own rendering of the object. While both still match, the script is not run again. See [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts).

**Script token** -- A named value written as `{{TokenName}}` and replaced at deployment time. Tokens are defined in `Product.json` or `Template.json`, and product tokens can be overridden per environment from the settings file or environment variables. See the [Script Tokens Reference](script-tokens.md).

**Scripted object** -- An object defined as a `.sql` file rather than a JSON declaration. It is never compared with a declaration and never removed by absence. See [Declared and Scripted Objects](declared-objects.md#declared-and-scripted-objects).

**Secondary server** -- SQL Server only: an additional server, such as an Availability Group secondary, listed in `Target:SecondaryServers` and quenched in parallel with the primary. See [Secondary Servers](schemaquench.md#secondary-servers).

**Sentinel** -- The error message `SCHEMASMITH: SHOULD NOT APPLY`. A script that raises it is logged as an intentional skip, not a failure. See [Script-Level Runtime Skip](schemaquench.md#script-level-runtime-skip).

**Server settings** -- Optional `ServerSettings.json` and `DatabaseSettings.json` files that declare how a server or a database should be configured. Each setting says whether to change it (`Fix`) and how to grade a difference that remains (`OnDrift`). See [Server and Database Settings](schema-packages.md#server-and-database-settings).

**Shears** -- Short for SchemaShears, the tool that carves a patch package from a full product. See the [SchemaShears Reference](schemashears.md).

**`ShouldApplyExpression`** -- A SQL predicate on a table, a table component, a script folder or a data delivery, evaluated against the target at deploy time. False leaves the item out of that deploy -- and a table component that already exists is then dropped under its drop flag. See [Conditional Deployment](schemaquench.md#shouldapplyexpression-and-conditional-deployment).

**`ShouldCast`** -- The SchemaTongs and DataTongs settings section whose flags choose what is extracted and how scripts are generated. See [ShouldCast Flags](schematongs.md#shouldcast-flags).

**`SmithySettings_`** -- The prefix of the environment variables that set any tool setting. A double underscore stands for one level of nesting, so `Target:Server` is `SmithySettings_Target__Server`. See [Environment Variables](configuration.md#environment-variables).

**State-based** -- The model SchemaSmith uses: you declare what the database should look like, and the tool computes and applies the difference. The contrast is migration-based, where you write the ordered change steps yourself. See [State-based vs migration-based](../guide/03-core-concepts.md#state-based-vs-migration-based).

## T

**Target** -- A server, database or schema that a run deploys to. The `Target` section of the settings holds the connection and the filters that narrow a run. See [Target](schemaquench.md#target).

**Template** -- A set of tables and scripts under `Templates/`, with its own `Template.json`, applied to every database its `DatabaseIdentificationScript` returns. One template can serve many databases. See [Products and Templates](../guide/03-core-concepts.md#products-and-templates).

**Tongs** -- The two extraction tools. SchemaTongs grips a live database's schema; DataTongs grips its reference data. See [The tool lifecycle](../guide/03-core-concepts.md#the-tool-lifecycle).

## U

**Unknown index** -- An index on a declared table, indexed view or materialized view that the package does not declare and that carries no ownership mark -- one made by hand or by another tool. It is left alone unless `DropUnknownIndexes` is on, and that is off by default. See [DropUnknownIndexes](configuration.md#dropunknownindexes).

## V

**`--Validate`** -- A SchemaQuench switch that lints a schema package from the files on disk, with no database connection. See [--Validate](validate.md).

**Validation script** -- An optional product script (`ValidationScript`) run against the server before a deployment; a false result stops the run. It answers "am I deploying to the correct server?" See [Settings intent](schema-packages.md#settings-intent).

**Variant** -- One of two or more same-named entries, each gated by its own `ShouldApplyExpression`, so a different definition applies on different targets. An optional `VariantName` labels each one in the log. See [Naming your variants](../guide/09-power-workflows.md#naming-your-variants).

**Version stamp** -- An optional script (`VersionStampScript`), on the product or on a template, that runs after the deployment to record the release. The product's stamp is skipped when any target failed. See [Settings intent](schema-packages.md#settings-intent).

## W

**WhatIf** -- A dry run, turned on with `--WhatIf` or `WhatIfONLY`. It logs the SQL the table steps would run and lists the scripts that would apply, without changing your objects. It still installs or updates the helper objects, and it shows the top level of changes, not every knock-on effect. See [WhatIf Mode](schemaquench.md#whatif-mode).

**Work unit** -- One run of a template against one database, or against one `(database, schema)` pair for a schema template. Up to `MaxThreads` work units of a template run at once. The docs also say "iteration". See [MaxThreads](schemaquench.md#maxthreads).

---

## Related Documentation

- [Core Concepts](../guide/03-core-concepts.md) -- The model behind these terms, in narrative order
- [FAQ](../guide/faq.md) -- Short answers to the questions people ask first
- [Schema Packages Reference](schema-packages.md) -- Package structure, folders and slots
- [SchemaQuench Reference](schemaquench.md) -- The deployment engine
