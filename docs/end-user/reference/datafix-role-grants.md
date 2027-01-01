# Datafix Role Grants Reference

Running a datafix through SchemaSmith means deploying under a *scoped* account — one with enough privilege to read, update, and back up data, but no ability to touch schema structure you didn't explicitly authorize. SchemaSmith itself performs no structural DDL under the datafix deployment profile; it executes the migration scripts you provide. Those scripts, however, often need targeted capabilities beyond basic reader/writer access — the most common being `CREATE TABLE` for rollback backup tables. The safe way to grant that is to give the deploy account *its own* schema (`datafix`) to create backup tables in: creating a table in a schema you own needs no rights over the product's own tables, so the account can back up and fix data without any power to alter or drop the schema it's deploying into.

The grant sets below are the recommended starting point for a `datafix_user` account on each supported engine. They are scoped to the minimum required for the Course 6 lab scenario: a price-defect fix across three tenant databases (`shop_tenant_a`, `shop_tenant_b`, `shop_tenant_c`). Treat them as a baseline to tighten per environment — production accounts should carry only the grants that the specific fix has been proven to need.

> **Provisional:** Treat these as the minimal baseline a datafix deploy role needs across all four engines (the Course 6 lab walks all four engines; MariaDB takes the same grant set as MySQL). Certify them against your own fix and environment — any grant a specific datafix doesn't actually exercise should be removed.

**What the account touches of SchemaSmith's.** With `KindleTheForge` and `UpdateTables` off, nothing in the run reads
or writes SchemaSmith's ownership or expression-map tables, and the kindle stamp is never checked (SchemaQuench checks it
only for a drift check or a run that updates tables, so the account needs no read on it). What
is left depends on what the package carries:

- **The run-once record** (`SchemaSmith.CompletedMigrationScripts` on SQL Server, `"SchemaSmith"."CompletedMigrationScripts"`
  on PostgreSQL, `SchemaSmith_CompletedMigrationScripts` on MySQL and MariaDB) — only while
  [`TrackRunOnceMigrations`](schemaquench.md#trackrunoncemigrations) is `true`, which this lab keeps so a fix runs once per
  database. The account needs `SELECT`, `INSERT` and `DELETE` on it (PostgreSQL: `USAGE` on the schema too). SchemaQuench
  checks before it runs the slot: on SQL Server it asks for `SELECT` and `INSERT` outright, and on every engine a read that
  fails for any reason other than the table not existing stops the run before the first script
  (`Cannot read which <slot> scripts have already run from <table>. Nothing in the slot was run …`, exit `2`), because a
  run-once script would otherwise run again. If a script applies and its record then cannot be inserted, the data change
  stands but the script is reported as failed (`The script applied, but could not be recorded as run, so the next deploy
  would run it again`). With `TrackRunOnceMigrations: false` the table is never touched and none of these grants is needed.
- **The unchanged-object stamp and SchemaSmith's grant routines** — only when the package carries object scripts (a
  folder declared with an `ObjectType`, such as `Procedures/`). See [Packages that carry object scripts](#packages-that-carry-object-scripts).
- **The deployment record** (`SchemaSmith.DeploymentHistory`, `"SchemaSmith"."DeploymentHistory"`,
  `SchemaSmith_DeploymentHistory`) — written by default for every run, a data fix included: a row when the run starts,
  finished when it ends, and this product's rows older than
  [`DeploymentHistoryRetentionDays`](schemaquench.md#deployment-record) removed. The account needs `SELECT`, `INSERT`,
  `UPDATE` and `DELETE` on it. Without
  them the fix still runs and the record is not kept, which a data fix (`KindleTheForge` and `UpdateTables` off) says in
  one Info line (`The deployment record could not be started …`), never a warning, so `--ExitNonZeroOnWarning` does not
  fail it. The same happens on a database whose helpers an earlier release kindled, which has no such table until a deploy
  with kindling on creates it (so until then the grant itself fails, the engine saying the table does not exist). Any other run warns.
- **MySQL and MariaDB progress** — the status-message poller reads `SchemaSmith_StatusMessages`, so the account needs
  `SELECT` on it. Without it the fix still runs and its messages are logged after each step instead of as they happen
  (`Live progress from the database is unavailable …`).

**Write access to SchemaSmith's other tables is deploy-level authority.** What the ownership and expression-map tables
hold decides what a deploy drops and what it treats as unchanged, so only accounts that deploy should be able to write
them. The grant sets below name each SchemaSmith table a datafix account needs, and on MySQL and MariaDB grant nothing
database-wide, since a database-wide grant includes those tables.

The sets below assume the lab's shape: migration scripts with tracking on, no object scripts.

---

## SQL Server

SQL Server separates server identity from database identity. One `LOGIN` covers authentication at the instance level; a `USER` inside each database maps that login to a database-level principal. You create the login once and repeat the `USER` + `GRANT` block for each tenant.

```sql
-- Server-level login (run against master)
CREATE LOGIN datafix_user WITH PASSWORD = 'DataFix!Demo123';

-- Repeat the block below in each tenant database: shop_tenant_a, shop_tenant_b, shop_tenant_c
USE shop_tenant_a;   -- substitute shop_tenant_b, shop_tenant_c for the other two
GO
CREATE USER datafix_user FOR LOGIN datafix_user;
GO

-- A dedicated schema the deploy user OWNS — backup tables land here
CREATE SCHEMA datafix AUTHORIZATION datafix_user;
GO

-- Reader/writer on the product data (dbo) — note: no structural rights on dbo
GRANT SELECT, INSERT, UPDATE ON SCHEMA::dbo TO datafix_user;

-- Create rollback-backup tables; they land in the owned 'datafix' schema
GRANT CREATE TABLE TO datafix_user;

-- SchemaSmith's tables exist once a deploy with kindling on has run against this database: grant these after it
-- SchemaSmith's run-once record, so a fix is marked as run and not run again
GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts TO datafix_user;
-- SchemaSmith's deployment record, so the fix is recorded like any deployment
GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith.DeploymentHistory TO datafix_user;
GO
```

**Why a dedicated `datafix` schema instead of `ALTER ON SCHEMA::dbo`.** `GRANT CREATE TABLE` authorizes the statement, but the new table still has to land *somewhere*. Creating it in `dbo` would additionally require `GRANT ALTER ON SCHEMA::dbo` — and that grant *also* lets the account drop and alter the product's own tables, a structural power a datafix account should never hold. Giving the account its own schema (`CREATE SCHEMA datafix AUTHORIZATION datafix_user`) sidesteps that entirely: it owns the schema, so `CREATE TABLE` there needs no rights over `dbo`. You get exactly the privilege you intend — back up and fix data, nothing structural on the product schema. This is also why it pays to verify what was actually granted: ask a DBA for "rights to create a table" and you may be handed `ALTER ON SCHEMA`, a drop capability in disguise.

**No `EXECUTE`.** A datafix run calls none of SchemaSmith's routines. If a fix script calls procedures or functions of
your own, grant `EXECUTE` on those by name (`GRANT EXECUTE ON dbo.your_procedure TO datafix_user`), never on the whole
schema or database.

**tempdb access** is implicit for any authenticated login; no explicit grant is needed for `#temp` tables.

---

## PostgreSQL

PostgreSQL security is built around cluster-level roles rather than per-database logins. You create one `ROLE` with `LOGIN` privilege, then grant it access to each database. As on SQL Server, the backup table goes in a schema the role *owns* (`datafix`) rather than in `public`: the role reads and writes the existing `public` tables but is given no `CREATE` on `public`, so it can neither add to nor drop the product's own tables. Note also that `GRANT … ON ALL TABLES` only covers tables existing at grant time — another reason the role's own backup table lives in a schema it owns rather than relying on a `public` grant.

```sql
-- Cluster-level role (run connected to postgres or any maintenance database)
CREATE ROLE datafix_user LOGIN PASSWORD 'DataFix!Demo123';

-- Repeat the block below for each tenant database.
-- In psql, use \connect to switch; in a non-interactive context, open a new
-- connection targeting each database.

\connect shop_tenant_a   -- substitute shop_tenant_b, shop_tenant_c for the other two

-- Allow the role to open a connection to this database
GRANT CONNECT   ON DATABASE shop_tenant_a TO datafix_user;

-- Temp space: allows CREATE TEMPORARY TABLE within a session on this database
GRANT TEMPORARY ON DATABASE shop_tenant_a TO datafix_user;

-- Read/write the product data, but no CREATE in public (no structural rights there)
GRANT USAGE ON SCHEMA public TO datafix_user;
GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA public TO datafix_user;

-- A dedicated schema the deploy user OWNS — backup tables go here
CREATE SCHEMA datafix AUTHORIZATION datafix_user;

-- SchemaSmith's tables exist once a deploy with kindling on has run against this database: grant these after it
-- SchemaSmith's run-once record, so a fix is marked as run and not run again
GRANT USAGE ON SCHEMA "SchemaSmith" TO datafix_user;
GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."CompletedMigrationScripts" TO datafix_user;
-- SchemaSmith's deployment record, so the fix is recorded like any deployment
GRANT SELECT, INSERT, UPDATE, DELETE ON "SchemaSmith"."DeploymentHistory" TO datafix_user;
```

**No `EXECUTE` grants.** A datafix run calls none of SchemaSmith's routines. PostgreSQL lets every role run a function
or procedure unless `EXECUTE` was revoked from `PUBLIC`; if yours was, grant it on the routines your fix calls, by name
(`GRANT EXECUTE ON FUNCTION public.your_function(integer) TO datafix_user`), never on the whole schema.

---

## MySQL

In MySQL a schema and a database are the same construct, so there is no schema-level grant layer, and a grant on
`shop_tenant_a.*` reaches every table in the database, SchemaSmith's own included. So the account is granted table by
table: the tables the fix changes, the backup table it creates, and the SchemaSmith tables a datafix run uses. MySQL
accepts a grant on a table that does not exist yet when `CREATE` is among the privileges that statement grants, so
`SELECT, INSERT, CREATE` on the backup table's name lets the fix create that table and no other. MariaDB takes the same
grants. A grant on a database or a table outlives it: a database created again under the same name brings the grant
back, so revoke a tenant's grants when the tenant goes.

```sql
-- User account (% means any host; tighten the host specifier in production)
CREATE USER IF NOT EXISTS 'datafix_user'@'%' IDENTIFIED BY 'DataFix!Demo123';

-- Repeat for each tenant database: shop_tenant_a, shop_tenant_b, shop_tenant_c
-- The tables the fix reads and changes, by name
GRANT SELECT, UPDATE ON `shop_tenant_a`.`OrderItem` TO 'datafix_user'@'%';
GRANT SELECT ON `shop_tenant_a`.`SalesOrder` TO 'datafix_user'@'%';
GRANT SELECT ON `shop_tenant_a`.`Product` TO 'datafix_user'@'%';

-- The backup table the fix creates: CREATE on this one name, not on the database
GRANT SELECT, INSERT, CREATE ON `shop_tenant_a`.`OrderItem_PriceFix_Backup` TO 'datafix_user'@'%';

-- SchemaSmith's tables exist once a deploy with kindling on has run against this database: grant these after it
-- SchemaSmith's run-once record, deployment record and progress messages
GRANT SELECT, INSERT, DELETE ON `shop_tenant_a`.`SchemaSmith_CompletedMigrationScripts` TO 'datafix_user'@'%';
GRANT SELECT, INSERT, UPDATE, DELETE ON `shop_tenant_a`.`SchemaSmith_DeploymentHistory` TO 'datafix_user'@'%';
GRANT SELECT ON `shop_tenant_a`.`SchemaSmith_StatusMessages` TO 'datafix_user'@'%';

-- Only if the fix scripts use temporary tables; the run itself does not need it
-- GRANT CREATE TEMPORARY TABLES ON `shop_tenant_a`.* TO 'datafix_user'@'%';
```

No `EXECUTE` on the database: a datafix run does not call SchemaSmith's routines. If a fix script calls routines of
your own, grant `EXECUTE` on those routines by name (`GRANT EXECUTE ON PROCEDURE shop_tenant_a.your_procedure TO …`).

---

## Packages that carry object scripts

The sets above are for migration scripts. A package that also carries object scripts (a folder declared with an
`ObjectType`, such as `Procedures/`) changes procedures, functions or views, which is closer to a deployment than a data
fix: the account needs rights on each object it changes, and SchemaSmith needs a few more of its own. Where you can, keep
object changes in a deployment and the data fix to data.

**The unchanged-object stamp.** With `Target:SkipUnchangedObjects` on (the default), each object script reads its stamp
before it runs and rewrites it after it applies, so the account needs `SELECT`, `INSERT` and `DELETE` on SchemaSmith's
`ScriptStamp` table. `SELECT` lets an unchanged script be skipped, and lets this account preview (`--WhatIf`) without a
warning. Without it the scripts still run every time, and the run says so once per target
(`The script stamps could not be read …`, naming the grant): a data fix as an information line, so
`ExitNonZeroOnWarning` does not fail it, a `--WhatIf` or `--Drift` run as a warning. When only the write is denied,
the run logs one `Could not record the script stamp` line per target.

**Grants carried across a drop.** A script that drops and recreates a module takes the module's grants with it, so
SchemaSmith reads them before the script runs and puts them back after. If it cannot read them, the script is refused
before anything changes, and the message names the grants to add.

### SQL Server

```sql
-- In each tenant database, beyond the set above
GRANT SELECT, INSERT, DELETE ON SchemaSmith.ScriptStamp TO datafix_user;
GRANT EXECUTE ON SchemaSmith.CapturePermissions TO datafix_user;
GRANT EXECUTE ON SchemaSmith.ReapplyPermissions TO datafix_user;
GRANT EXECUTE ON SchemaSmith.CaptureSignatures TO datafix_user;
GRANT EXECUTE ON SchemaSmith.ReapplySignatures TO datafix_user;
-- Each object the scripts change, by name
GRANT ALTER, VIEW DEFINITION ON dbo.your_procedure TO datafix_user;
```

Write the scripts to change the object in place (`CREATE OR ALTER`). Even then the signature routines are called,
because an in-place change still removes a module's signatures and SchemaSmith reads them first; the permission routines
are called for a script that drops the object. Grant them by name, as above, and not on the `SchemaSmith` schema: some
of SchemaSmith's routines write the tables that decide what a deployment drops. A signed module also needs the rights to
sign it again, which this set does not cover.

### PostgreSQL

Object scripts are not this account's job unless the routines live in a schema it owns. `CREATE OR REPLACE` needs
`CREATE` on the object's schema as well as ownership of the object, and `CREATE` on `public` is the structural power the
set above leaves out on purpose.

### MySQL and MariaDB

```sql
-- In each tenant database, beyond the set above
GRANT SELECT, INSERT, DELETE ON `shop_tenant_a`.`SchemaSmith_ScriptStamp` TO 'datafix_user'@'%';
GRANT EXECUTE ON PROCEDURE `shop_tenant_a`.SchemaSmith_CapturePermissions TO 'datafix_user'@'%';
GRANT EXECUTE ON PROCEDURE `shop_tenant_a`.SchemaSmith_ReapplyPermissions TO 'datafix_user'@'%';
-- A procedure script drops the routine and creates it again
GRANT CREATE ROUTINE ON `shop_tenant_a`.* TO 'datafix_user'@'%';
GRANT ALTER ROUTINE ON PROCEDURE `shop_tenant_a`.`your_procedure` TO 'datafix_user'@'%';
-- To give back the grants the drop took
GRANT GRANT OPTION ON `shop_tenant_a`.* TO 'datafix_user'@'%';
```

The grants are put back with the account's own rights, so it needs `GRANT OPTION` on the database. On the routine alone
it is not enough: the drop removes it with the routine. `GRANT OPTION` on the database lets the account pass on any right
it holds there, so give it only to an account whose rights you would let it share. Without it the script still applies,
its grants are not put back, and the run fails (exit `2`) with
`The script applied, but the grants its DROP took off <routine> could not be put back: … Put them back by hand:` followed
by each `GRANT` to run.

On MySQL 5.7.16 to 5.7.22 and MariaDB 10.2.13 to 10.2.16 the run fails this way even with `GRANT OPTION` on the database.
Those versions give the account that creates a routine no right on it (they warn `Failed to grant EXECUTE and ALTER
ROUTINE privileges`), so the account has nothing on the new routine to pass on: the script applies, its grants are not
put back, and the run fails (exit `2`), saying so and listing each `GRANT` to put back by hand. Run those statements as an account that
holds the rights, and the routine's grants are as they were before the script. If an account is to run such scripts
unattended on those versions, it can instead be given `ALTER ROUTINE` and `EXECUTE` on the database before the run:

```sql
-- Only on MySQL 5.7.16 to 5.7.22 and MariaDB 10.2.13 to 10.2.16
GRANT ALTER ROUTINE, EXECUTE ON `shop_tenant_a`.* TO 'datafix_user'@'%';
```

That reaches every routine in the database, not only the ones the package changes: the account may then alter, drop and
run any of them, and with `GRANT OPTION` give those rights to others. Give it only where that is acceptable. MySQL 5.7.23
and later, MySQL 8.0 and MariaDB 10.2.17 and later give the creator its rights on the routine, and need neither.

On MySQL 8.0.16 and later, a routine created by an account that holds `SYSTEM_USER` (`root`, for one) can be dropped only
by an account that holds it too, which a datafix account should not: have routines a datafix may change created by an
ordinary deploying account.

### After a deploy that re-installs SchemaSmith's helpers

On SQL Server, MySQL and MariaDB, re-installing the helpers drops and recreates SchemaSmith's routines, and a grant on a
routine by name goes with it. That happens on a deploy with `KindleTheForge` on when the installed helpers do not match
what this run would install. The causes include a new SchemaSmith version, `--ForceReKindle`, a different server major
version, and on SQL Server a change to `Target:UnsupportedFeaturePolicy` or to how the schema model is read
(`Target:CompatEncoding`, or the database's compatibility level crossing 130); on MySQL and MariaDB a change to the
server's `sql_mode`. The deploy log says
`Kindling the forge` when it re-installs, and `Kindle stamp current … skipping kindle` when it does not. Until the grants
are back, the datafix account's object scripts are refused before anything changes, naming the routine.

Keep the grants as a script and run it after any deploy that logs `Kindling the forge`.

SQL Server, in each tenant database:

```sql
GRANT EXECUTE ON SchemaSmith.CapturePermissions TO datafix_user;
GRANT EXECUTE ON SchemaSmith.ReapplyPermissions TO datafix_user;
GRANT EXECUTE ON SchemaSmith.CaptureSignatures TO datafix_user;
GRANT EXECUTE ON SchemaSmith.ReapplySignatures TO datafix_user;
```

MySQL and MariaDB, in each tenant database:

```sql
GRANT EXECUTE ON PROCEDURE `shop_tenant_a`.SchemaSmith_CapturePermissions TO 'datafix_user'@'%';
GRANT EXECUTE ON PROCEDURE `shop_tenant_a`.SchemaSmith_ReapplyPermissions TO 'datafix_user'@'%';
```

PostgreSQL is not affected: its helpers are replaced in place, which keeps their grants, and the account needs only
`USAGE` on the schema.

---

## Upgrading a datafix account from an earlier release

1. **Deploy once with kindling on, as a deploying account.** That installs this release's helpers, the deployment
   record's table among them. Until then a datafix run still works on the earlier helpers and says, in one information
   line, `The deployment record could not be started (…); the deploy goes on without it.`, and a `GRANT` on the
   deployment record fails, because the table does not exist yet.
2. **Grant the deployment record:** `SELECT`, `INSERT`, `UPDATE` and `DELETE` on `SchemaSmith.DeploymentHistory`
   (PostgreSQL: `"SchemaSmith"."DeploymentHistory"`; MySQL and MariaDB: `SchemaSmith_DeploymentHistory`).
3. **On MySQL and MariaDB, replace a database-wide grant with the table-by-table set above.** Adding the table grants
   leaves an earlier database-wide grant in force, write access to SchemaSmith's ownership and expression-map tables
   included. Revoke what it held (for the set the earlier version of this page gave,
   `REVOKE SELECT, INSERT, UPDATE, CREATE, CREATE TEMPORARY TABLES, EXECUTE ON shop_tenant_a.* FROM 'datafix_user'@'%'`),
   or drop the account and create it again, then check that `SHOW GRANTS FOR 'datafix_user'@'%'` lists no
   `ON shop_tenant_a.*` line. Give `CREATE TEMPORARY TABLES` back only if the fix scripts use temporary tables. Include the progress messages' `SELECT`:
   without it a run warns that live progress is unavailable, which `ExitNonZeroOnWarning` turns into
   a failure. On SQL Server and PostgreSQL, the schema-wide `EXECUTE` an earlier version of this page gave can go.
4. **An account that runs object scripts:** run the re-grant script from
   [After a deploy that re-installs SchemaSmith's helpers](#after-a-deploy-that-re-installs-schemasmiths-helpers),
   since step 1 re-installed them.

---

## Privilege summary across engines

The same capabilities, side by side, so you can hand a DBA one row per engine and verify what came back against it.

| Capability | SQL Server | PostgreSQL | MySQL | MariaDB |
|---|---|---|---|---|
| Reader/writer on data | `GRANT SELECT, INSERT, UPDATE ON SCHEMA::dbo` | `GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA public` | the privileges the fix uses, on each table it reads or changes, by name (`GRANT SELECT, UPDATE ON db.<table>`; `GRANT SELECT` on one it only reads) | as MySQL |
| Backup table creation | `GRANT CREATE TABLE` + `CREATE SCHEMA datafix AUTHORIZATION datafix_user` (owns the schema) | `CREATE SCHEMA datafix AUTHORIZATION datafix_user` (owns it; no `CREATE` on `public`) | `GRANT SELECT, INSERT, CREATE ON db.<backup table>` (that one name; no `CREATE` on the database) | as MySQL |
| Temp space | Implicit for authenticated logins | `GRANT TEMPORARY ON DATABASE` | `GRANT CREATE TEMPORARY TABLES ON db.*`, only if the fix scripts use temporary tables | as MySQL |
| Your own routines the fix calls | `GRANT EXECUTE ON dbo.<routine>`, each by name | none unless `EXECUTE` was revoked from `PUBLIC`; then `GRANT EXECUTE ON FUNCTION public.<routine>(…)`, each by name | `GRANT EXECUTE ON PROCEDURE db.<routine>`, each by name | as MySQL |
| Run-once record (`TrackRunOnceMigrations: true`) | `GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts` | `GRANT USAGE ON SCHEMA "SchemaSmith"` + `GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."CompletedMigrationScripts"` | `GRANT SELECT, INSERT, DELETE ON db.SchemaSmith_CompletedMigrationScripts` | as MySQL |
| Deployment record | `GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith.DeploymentHistory` | `GRANT SELECT, INSERT, UPDATE, DELETE ON "SchemaSmith"."DeploymentHistory"` (with the schema `USAGE` above) | `GRANT SELECT, INSERT, UPDATE, DELETE ON db.SchemaSmith_DeploymentHistory` | as MySQL |
| Progress messages | not used | not used | `GRANT SELECT ON db.SchemaSmith_StatusMessages` | as MySQL |
| Unchanged-object stamp (object scripts only) | `GRANT SELECT, INSERT, DELETE ON SchemaSmith.ScriptStamp` | `GRANT USAGE ON SCHEMA "SchemaSmith"` + `GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."ScriptStamp"` | `GRANT SELECT, INSERT, DELETE ON db.SchemaSmith_ScriptStamp` | as MySQL |
| Grants carried across a drop (object scripts only) | `GRANT EXECUTE` on `SchemaSmith.CapturePermissions`, `ReapplyPermissions`, `CaptureSignatures`, `ReapplySignatures`, each by name, again after a helper re-install | not needed | `GRANT EXECUTE ON PROCEDURE` on `db.SchemaSmith_CapturePermissions` and `db.SchemaSmith_ReapplyPermissions`, again after a helper re-install, and `GRANT GRANT OPTION ON db.*` | as MySQL |
| Changing the objects (object scripts only) | `GRANT ALTER, VIEW DEFINITION ON dbo.<object>`, each by name | not this account's job, unless the routine is in a schema it owns | `GRANT CREATE ROUTINE ON db.*` + `GRANT ALTER ROUTINE ON PROCEDURE db.<routine>` | as MySQL |
