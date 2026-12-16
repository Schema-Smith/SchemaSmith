# FAQ

Frequently asked questions: the ones people ask before they point SchemaSmith at a database they care about, answered in a few sentences each. Every answer links to the page that has the detail.

Everything here applies to **SQL Server**, **PostgreSQL**, **MySQL**, and **MariaDB** unless an answer says otherwise. For the vocabulary, see the [Glossary](../reference/glossary.md).

---

## The basics

### What it is

**Q:** What is SchemaSmith?

SchemaSmith is a set of four command-line tools for state-based database schema management. You keep the desired shape of your databases as files in source control -- tables as JSON, views and procedures as SQL -- and the tools compare those files with a live database and make the changes needed to match. Start with [Why SchemaSmith](01-why-schemasmith.md).

### State vs. steps

**Q:** How is this different from a migration-script tool?

A migration-script tool runs an ordered chain of change scripts that you write: add this column, drop that index. Each script assumes the database is in the state the previous one left it in. SchemaSmith works from the other end: you declare what the table should look like, and SchemaQuench reads the target, works out the difference and generates the DDL for that target. The same package brings a database that is three releases behind and one that is current to the same state.

The step-by-step work that cannot be declared -- a backfill, a split, a data transform -- still has a place: migration scripts, which run once per target and are recorded. See [State-based vs migration-based](03-core-concepts.md#state-based-vs-migration-based).

### The four tools

**Q:** What does each tool do?

- **SchemaTongs** extracts a live database into a schema package.
- **SchemaQuench** deploys a schema package to a server. It also previews (`--WhatIf`), checks for drift (`--Drift`) and lints a package with no database (`--Validate`).
- **DataTongs** extracts reference data as deployable scripts.
- **SchemaShears** builds a patch package -- a chosen subset of a full package -- for a targeted deployment.

See [The tool lifecycle](03-core-concepts.md#the-tool-lifecycle).

### Engines and versions

**Q:** Which databases and versions are supported?

| Engine | Oldest supported version |
|---|---|
| SQL Server | 2008 (database compatibility level 100 or higher) |
| PostgreSQL | 12 |
| MySQL | 5.7.16 on the 5.7 line; 8.0.11 on the 8.0 line |
| MariaDB | 10.2.13 |

The tools check this themselves. A server below the floor is refused with a clear message before any work begins. Above the floor, SchemaQuench adapts the DDL it generates to each target's version, and a feature an older target cannot take is left off and reported rather than failing the run -- unless you ask for a failure. Each release is also tested against the newest version each vendor ships. See [Engine Version Compatibility](../reference/engine-compatibility.md).

### One engine per package

**Q:** Can one package deploy to more than one engine?

No. The four engines share one package format and one workflow, but each package declares a single `Platform` and is written in that engine's own DDL. A MySQL package targets MySQL and a MariaDB package targets MariaDB; neither applies to the other. See [One toolset, four engines](01-why-schemasmith.md#one-toolset-four-engines).

### What you install

**Q:** What do I have to install?

Four self-contained executables, for Windows, macOS and Linux on x64 and ARM64. There is no .NET runtime to install and no service to run. Install with winget or Chocolatey, a `.deb` or `.rpm` package, the AUR, or `install.sh`; a Docker image carries SchemaQuench alone for places where nothing may be installed. See [Installation](installation.md).

### Version numbers

**Q:** How are releases numbered?

By date: the year and month of the release, then a count of releases within that month -- `2026.12.0`, then `2026.12.1`. A breaking change is listed under **Breaking Changes** in the release notes of the release that makes it. Releases before `2026.12.0` used `2.x` numbers.

### Licence

**Q:** Is SchemaSmith free? Is it open source?

It is free to use for any purpose, at any scale, under the SchemaSmith Community License (SSCL v2.0), and it is source-available rather than open source: you may read, build and modify the source for your own use, but not redistribute it or offer it as a hosted service. The [License FAQ](../../../LICENSE-FAQ.md) answers the questions procurement and legal teams ask.

---

## Getting started

### First steps

**Q:** How do I get started?

Install the tools, then follow the [Quick Start](02-quick-start.md): it stands up demo databases in Docker, extracts one with SchemaTongs, deploys it with SchemaQuench and walks through a change. No Docker? [Use Your Own Server](use-your-own-server.md) runs the same demo against a server you already have.

### Existing databases

**Q:** Can I adopt a database that already exists?

Yes, and it is the usual way in. Run SchemaTongs against the database and it writes a schema package that describes it as it stands; commit that and you have a baseline. You do not have to bring everything under management at once. A table SchemaSmith has never managed is never dropped, and an index nobody declared is left alone unless you turn `DropUnknownIndexes` on, which is off by default. See [The adoption approach](11-edge-cases.md#the-adoption-approach).

### Existing migrations

**Q:** Do I have to port my existing migration scripts?

No. The old scripts have already done their work. You extract the database's current state and that becomes the package. From then on, a change that can be declared is declared, and a change that cannot -- a backfill or a data transform -- goes in a migration script, which runs once per target and is recorded in a tracking table in that database. See [Coming from migration tools](01-why-schemasmith.md#coming-from-migration-tools).

### Side by side

**Q:** Can it run beside the tool I use today?

Yes. SchemaSmith touches the objects its package declares and the tables it has marked as its own, and leaves the rest of the database alone, so both can run while you move over. See [Coming from migration tools](01-why-schemasmith.md#coming-from-migration-tools).

### Inside a package

**Q:** What is in a schema package?

A folder. `Product.json` sits at the root and names the engine and the templates. Each template holds the definition of one kind of database: tables as JSON files, and views, functions, procedures and triggers as plain `.sql` files. It diffs, merges and reviews like any other code, and SchemaQuench can also read it as a ZIP. See [Schema packages](03-core-concepts.md#schema-packages).

### Changing a table

**Q:** How do I change a table without writing an ALTER?

Edit the table's JSON file -- add the column, change the type, add the index -- commit it, and run SchemaQuench. It compares the file with each target and generates the statements that target needs. See [Modifying a table](04-defining-your-schema.md#modifying-a-table).

### Renames

**Q:** How does it know a rename from a drop and an add?

It cannot tell from the files alone, so you say so: set `OldName` on the table or column, and SchemaQuench renames the object and keeps its data. See [Table and column renames](11-edge-cases.md#table-and-column-renames-via-oldname).

---

## Deploying

### Preview first

**Q:** Can I see what a deployment will do before it runs?

Yes. `SchemaQuench --WhatIf` logs the SQL the table steps would run and lists every script that would apply, and changes none of your objects. Two things to know: it still installs or updates SchemaSmith's own helper objects, so it needs the same permissions as a real run, and it shows the top level of changes -- an effect that only appears once an earlier change has landed is not in the preview. See [WhatIf Mode](../reference/schemaquench.md#whatif-mode).

### Data changes

**Q:** Does SchemaSmith handle data as well as schema?

Reference data, yes. DataTongs extracts the rows of the tables you name, and SchemaQuench delivers them in foreign-key order, inserting, updating and optionally deleting to match. For a one-off transformation during a release, write a migration script: it runs once per target at the point in the sequence you choose. See [FK-aware data delivery](09-power-workflows.md#fk-aware-data-delivery-with-datatongs) and [Migration scripts](11-edge-cases.md#migration-scripts).

### Many databases

**Q:** Can one package deploy to many databases or tenants?

Yes. A template runs against every database its identification query returns, so one definition can serve fifty customer databases, several at a time. On SQL Server and PostgreSQL a schema template does the same across schemas inside one database. One target's failure does not stop the others by default. See [Multi-Tenant Deployments](10-multi-tenant-deployments.md).

### Large tables

**Q:** Will an index or column change lock a large table?

By default SchemaQuench runs the plain statements, which take the locks the engine takes. Set `OnlineApply` to `Prefer` or `Require` and it uses the engine's lower-lock forms where the engine has them. See [OnlineApply](../reference/configuration.md#onlineapply).

### CI pipelines

**Q:** Can I run it in a CI/CD pipeline?

Yes; it is built for that. Every setting can come from an environment variable with the `SmithySettings_` prefix, the package can be deployed straight from a ZIP artifact, and each tool exits with a code a pipeline can act on: `0` for success, `1` for finished but incomplete, `2` for a failure you can fix. `SchemaQuench --Validate` lints a package with no database at all, so it can run on every commit. There is a ready-made GitHub Action, and worked examples for Jenkins, GitLab CI and Azure DevOps. See [CI/CD Integration](07-cicd-integration.md).

### Secrets

**Q:** Where do credentials go?

In your pipeline's secret store, handed to the tools as environment variables. The settings file in the repository need hold nothing sensitive. When a tool logs its configuration, a value whose name looks sensitive -- `Password`, `Secret`, `Token`, `ConnectionString` and the like -- is written as `***`. See [Secret management](07-cicd-integration.md#secret-management).

### Permissions

**Q:** What rights does the deploy login need?

A full deployment installs SchemaSmith's helper objects, changes your tables and runs your scripts, so it needs the rights to do those three things on your engine. A deployment that only runs data-fix scripts needs far less. See [Permissions](../reference/schemaquench.md#permissions) and the [Datafix Role Grants](../reference/datafix-role-grants.md).

---

## Safety

### Drops

**Q:** Will it drop my tables or columns?

It can, and you decide. A table or column you remove from the package is dropped on the next deployment by default, because the package is the declared state. The limits and controls:

- A table is only ever a candidate if this product owns it. Tables made by hand, by another tool or by another product are never dropped.
- Each kind of drop has its own setting, such as `DropTablesRemovedFromProduct` and `DropColumnsRemovedFromProduct`. Set one to `false` for an environment, a product or a template -- or, for the column, key, constraint and index settings, in a single table's file -- and nothing below that level can turn it back on.
- `PreventDrop` on a table protects it for good, even after it leaves the package.
- `Target:DestructiveChangePolicy` set to `fail` refuses any drop of a table or column you have not named for that run. The default, `warn`, performs the drop and lists it in the deployment summary with the table's row count.
- The optional recyclebin hooks move a removed table aside for a retention period instead of dropping it. They do not cover columns.

See [Drop cascade](../reference/schema-packages.md#drop-cascade) and [DestructiveChangePolicy](../reference/configuration.md#destructivechangepolicy).

### Changes by hand

**Q:** What happens to a change someone makes directly on a server?

If it touches an object the package declares, the next deployment puts the declared definition back. If it is outside the package -- a table nobody declared, an extra index -- it stays, unless you have turned on the setting that removes it. To find out without changing anything, run `SchemaQuench --Drift`: it exits `0` when a deployment would change nothing and `5` when a target has drifted. See [Drift Checks](../reference/schemaquench.md#drift-checks).

### Failure mid-deploy

**Q:** What happens if a deployment fails part-way through?

That database's deployment stops at the failure. Everything completed before it stays in place; SchemaQuench does not hold one transaction around a whole deployment. Other databases in the same run carry on by default, and the run exits `2`. `SchemaQuench - Failures.log` names each target that failed, with its error. The version stamp is not written, so nothing claims the release is deployed.

Recovery is a re-run. Fix the cause and deploy the same package again: SchemaQuench compares each object with the live database, so what already landed is left alone and the rest is applied. See [When a deploy fails part-way](08-rollback-and-recovery.md#when-a-deploy-fails-part-way).

### Transactions

**Q:** What runs in a transaction?

SchemaQuench opens no transaction of its own on any engine, so the answer is the engine's:

- **SQL Server** -- each generated statement commits as it completes. A failed step keeps what ran before the failing statement. A table rebuild runs in one transaction and leaves the original table untouched if it fails.
- **PostgreSQL** -- each step is one call, which PostgreSQL runs as one transaction. A failure rolls that whole step back. The exception is work `OnlineApply` queues, such as `CREATE INDEX CONCURRENTLY`, which runs statement by statement afterwards.
- **MySQL and MariaDB** -- every DDL statement commits on its own and cannot be rolled back.

Your own scripts run as written, so a transaction you open in a script behaves as it would in a query window. See [Transactions and Atomicity](../reference/schemaquench.md#transactions-and-atomicity).

### Resuming

**Q:** Do I have to start a long deployment again from the top?

No. SchemaQuench records each completed step and script to checkpoint files as it goes. Run again with `--ResumeQuench` and it skips what the failed run completed and picks up at the first step that did not. A run that finishes cleanly deletes its checkpoints. Set `--CheckpointDirectory` if your runner's temp storage does not survive between runs. See [Checkpoint and Resume](../reference/schemaquench.md#checkpoint-and-resume).

### Rollback

**Q:** How do I roll back a release?

Deploy the previous release's package. SchemaQuench computes the difference in that direction the same way it does going forward: procedures, functions and views return to their prior definitions, and tables, columns and indexes the newer release added are removed, subject to your drop settings. What it cannot bring back is data: a dropped column's values are gone, so preserve them first when they matter. Preview a rollback with `--WhatIf` and read the drops it lists. See [Rollback and Recovery](08-rollback-and-recovery.md).

---

## In your database

### What is installed

**Q:** What does SchemaSmith put in my database?

Helper procedures and functions, and a small set of tracking tables -- eight on SQL Server and PostgreSQL, nine on MySQL and MariaDB. They record which migration scripts have run, what each object script last applied, what each deployment did, and similar state. On SQL Server and PostgreSQL they live in a schema named `SchemaSmith`; on MySQL and MariaDB, which have no schemas inside a database, they sit in the database with a `SchemaSmith_` prefix.

They go into the databases you deploy to and, because SchemaTongs uses the same helpers, the databases you extract from. Nothing is installed anywhere else on the server. The comparing is done by those procedures inside the database, so a DBA can read every one of them with the engine's own tools. See [What SchemaSmith Installs](../reference/schemaquench.md#what-schemasmith-installs-in-your-database).

### Upgrading

**Q:** What happens to the helper objects when I upgrade the tools?

Nothing you have to do. Each database holds a hash of the helpers it was given. At the start of a deployment SchemaQuench compares that with its own, and when they differ it reinstalls them before touching your objects. See [Upgrading and uninstalling](installation.md#upgrading-and-uninstalling).

### Walking away

**Q:** Can I stop using SchemaSmith?

Yes. Your tables, indexes, procedures and data are ordinary objects with no dependency on the tools. Uninstalling the tools leaves the helper objects in each database, inert. To remove them too, drop the `SchemaSmith` schema and its contents (or the `SchemaSmith_` objects on MySQL and MariaDB); the reference has the script for each engine. Nothing of yours goes with them. On SQL Server the ownership marks stay behind as extended properties on your tables and indexes; they are harmless, and the reference shows how to remove them. The package stays useful as well: it is JSON and plain SQL files. See [Removing it](../reference/schemaquench.md#what-schemasmith-installs-in-your-database).

### Telemetry

**Q:** Do the tools phone home?

No. The tools connect only to the databases you configure. There is no telemetry, no usage reporting, no update check and no licence check. See the [Security Posture](../../../SECURITY-POSTURE.md).

### The deploy history

**Q:** Can I see when a database was last deployed, and from what?

Yes, with a query. Each deployment writes a row to the `DeploymentHistory` helper table in the target: when it started and finished, the outcome, the tool version, the package's content hash and who ran it. Every run also writes a deployment summary, as JSON and as Markdown, beside its logs. See [Deployment Record](../reference/schemaquench.md#deployment-record).

---

## More help

Something not answered here? [Troubleshooting](12-troubleshooting.md) covers the common failures and how to read the logs, and the [reference documentation](../README.md#reference) has the full detail on every setting.
