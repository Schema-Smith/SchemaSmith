# Datafix Role Grants Reference

Running a datafix through SchemaSmith means deploying under a *scoped* account — one with enough privilege to read, update, and back up data, but no ability to touch schema structure you didn't explicitly authorize. SchemaSmith itself performs no structural DDL under the datafix deployment profile; it executes the migration scripts you provide. Those scripts, however, often need targeted capabilities beyond basic reader/writer access — the most common being `CREATE TABLE` for rollback backup tables. The safe way to grant that is to give the deploy account *its own* schema (`datafix`) to create backup tables in: creating a table in a schema you own needs no rights over the product's own tables, so the account can back up and fix data without any power to alter or drop the schema it's deploying into.

The grant sets below are the recommended starting point for a `datafix_user` account on each supported engine. They are scoped to the minimum required for the Course 6 lab scenario: a price-defect fix across three tenant databases (`shop_tenant_a`, `shop_tenant_b`, `shop_tenant_c`). Treat them as a baseline to tighten per environment — production accounts should carry only the grants that the specific fix has been proven to need.

> **Provisional:** Treat these as the minimal baseline a datafix deploy role needs across all four engines (the Course 6 lab exercises SQL Server, PostgreSQL, and MySQL; MariaDB uses the same grant set as MySQL). Certify them against your own fix and environment — any grant a specific datafix doesn't actually exercise should be removed.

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
- **The unchanged-object stamp** (`SchemaSmith.ScriptStamp`, `"SchemaSmith"."ScriptStamp"`, `SchemaSmith_ScriptStamp`) — only
  when the package carries object scripts (a folder declared with an `ObjectType`, such as `Procedures/`) and
  `Target:SkipUnchangedObjects` is on (the default). Each such script reads its stamp before it runs and rewrites it after it
  applies, so the account needs `SELECT`, `INSERT` and `DELETE` on the table. Without them the scripts still run every time:
  SQL Server logs each denied statement as an error; PostgreSQL, MySQL and MariaDB say nothing when the read is denied; and
  every engine logs one `Could not record the script stamp` line per target when only the write is. A script that drops and
  recreates a procedure, function or view also calls SchemaSmith's `CapturePermissions` and `ReapplyPermissions` routines to
  carry the module's grants across the drop (SQL Server: `EXECUTE` on them; PostgreSQL: `USAGE` on the `"SchemaSmith"`
  schema, routines being executable by default; MySQL and MariaDB: the `EXECUTE ON db.*` below covers them); without that,
  the recreated module comes back with no grants. On MySQL and MariaDB these routines run with the account's own rights, so
  putting a grant back also needs the account to be able to give it (`GRANT OPTION`); a grant it cannot give is reported
  and left off. The change audit is read, best-effort, only after such a re-apply -- a
  denied read leaves the report `instrumented: false` and nothing else.
- **The deployment record** (`SchemaSmith.DeploymentHistory`, `"SchemaSmith"."DeploymentHistory"`,
  `SchemaSmith_DeploymentHistory`) — written by default for every run, a data fix included: a row when the run starts,
  finished when it ends, and this product's rows older than
  [`DeploymentHistoryRetentionDays`](schemaquench.md#deployment-record) removed. The account needs `SELECT`, `INSERT`,
  `UPDATE` and `DELETE` on it (MySQL and MariaDB: `DELETE` on the table; the tenant-wide grant covers the rest). Without
  them the fix still runs and the record is not kept, which a data fix (`KindleTheForge` and `UpdateTables` off) says in
  one Info line (`The deployment record could not be started …`), never a warning, so `--ExitNonZeroOnWarning` does not
  fail it. The same happens on a database whose helpers an earlier release kindled, which has no such table until a deploy
  with kindling on creates it (so until then the grant itself fails, the engine saying the table does not exist). Any other run warns.
- **MySQL and MariaDB progress** — the status-message poller reads `SchemaSmith_StatusMessages` through the tenant-wide
  `SELECT` below; nothing more is needed.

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

-- Ancillary stored procedures and functions the fix may call
GRANT EXECUTE ON SCHEMA::dbo TO datafix_user;
-- SchemaSmith's run-once record, so a fix is marked as run and not run again
GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts TO datafix_user;
-- SchemaSmith's deployment record, so the fix is recorded like any deployment
GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith.DeploymentHistory TO datafix_user;
GO
```

**Why a dedicated `datafix` schema instead of `ALTER ON SCHEMA::dbo`.** `GRANT CREATE TABLE` authorizes the statement, but the new table still has to land *somewhere*. Creating it in `dbo` would additionally require `GRANT ALTER ON SCHEMA::dbo` — and that grant *also* lets the account drop and alter the product's own tables, a structural power a datafix account should never hold. Giving the account its own schema (`CREATE SCHEMA datafix AUTHORIZATION datafix_user`) sidesteps that entirely: it owns the schema, so `CREATE TABLE` there needs no rights over `dbo`. You get exactly the privilege you intend — back up and fix data, nothing structural on the product schema. This is also why it pays to verify what was actually granted: ask a DBA for "rights to create a table" and you may be handed `ALTER ON SCHEMA`, a drop capability in disguise.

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

-- Ancillary functions and procedures the fix may call
GRANT EXECUTE ON ALL FUNCTIONS  IN SCHEMA public TO datafix_user;
GRANT EXECUTE ON ALL PROCEDURES IN SCHEMA public TO datafix_user;
-- SchemaSmith's run-once record, so a fix is marked as run and not run again
GRANT USAGE ON SCHEMA "SchemaSmith" TO datafix_user;
GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."CompletedMigrationScripts" TO datafix_user;
-- SchemaSmith's deployment record, so the fix is recorded like any deployment
GRANT SELECT, INSERT, UPDATE, DELETE ON "SchemaSmith"."DeploymentHistory" TO datafix_user;
```

---

## MySQL

In MySQL a schema and a database are the same construct, so there is no separate schema-level grant layer. Tenant isolation maps directly to per-database grants on `shop_tenant_a.*`, `shop_tenant_b.*`, and `shop_tenant_c.*`. The `CREATE` privilege in the `.*` wildcard covers both `CREATE TABLE` (permanent tables) and is paired with `CREATE TEMPORARY TABLES` as a separate privilege for temporary tables.

```sql
-- User account (% means any host; tighten the host specifier in production)
CREATE USER IF NOT EXISTS 'datafix_user'@'%' IDENTIFIED BY 'DataFix!Demo123';

-- Repeat for each tenant database: shop_tenant_a, shop_tenant_b, shop_tenant_c
GRANT SELECT, INSERT, UPDATE, CREATE ON `shop_tenant_a`.* TO 'datafix_user'@'%';
-- SELECT / INSERT / UPDATE: reader/writer on existing data
-- CREATE: backup table creation (schema==database, so no separate schema-level grant needed)

GRANT CREATE TEMPORARY TABLES ON `shop_tenant_a`.* TO 'datafix_user'@'%';
-- Temp space: CREATE TEMPORARY TABLES is a distinct privilege from CREATE in MySQL

GRANT EXECUTE ON `shop_tenant_a`.* TO 'datafix_user'@'%';
-- Ancillary stored procedures and functions the fix may call, and SchemaSmith's CapturePermissions and
-- ReapplyPermissions when an object script recreates a module; a fix needs no EXECUTE for SchemaSmith otherwise
GRANT DELETE ON `shop_tenant_a`.`SchemaSmith_CompletedMigrationScripts` TO 'datafix_user'@'%';
-- SchemaSmith's run-once record: SELECT and INSERT come with the grant above
GRANT DELETE ON `shop_tenant_a`.`SchemaSmith_DeploymentHistory` TO 'datafix_user'@'%';
-- SchemaSmith's deployment record: SELECT, INSERT and UPDATE come with the grant above

FLUSH PRIVILEGES;
```

---

## Privilege summary across engines

The same capabilities, side by side, so you can hand a DBA one row per engine and verify what came back against it.

| Capability | SQL Server | PostgreSQL | MySQL | MariaDB |
|---|---|---|---|---|
| Reader/writer on data | `GRANT SELECT, INSERT, UPDATE ON SCHEMA::dbo` | `GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA public` | `GRANT SELECT, INSERT, UPDATE ON db.*` | `GRANT SELECT, INSERT, UPDATE ON db.*` |
| Backup table creation | `GRANT CREATE TABLE` + `CREATE SCHEMA datafix AUTHORIZATION datafix_user` (owns the schema) | `CREATE SCHEMA datafix AUTHORIZATION datafix_user` (owns it; no `CREATE` on `public`) | `GRANT CREATE ON db.*` | `GRANT CREATE ON db.*` |
| Temp space | Implicit for authenticated logins | `GRANT TEMPORARY ON DATABASE` | `GRANT CREATE TEMPORARY TABLES ON db.*` | `GRANT CREATE TEMPORARY TABLES ON db.*` |
| Execute ancillary routines | `GRANT EXECUTE ON SCHEMA::dbo` | `GRANT EXECUTE ON ALL FUNCTIONS/PROCEDURES IN SCHEMA public` | `GRANT EXECUTE ON db.*` | `GRANT EXECUTE ON db.*` |
| Run-once record (`TrackRunOnceMigrations: true`) | `GRANT SELECT, INSERT, DELETE ON SchemaSmith.CompletedMigrationScripts` | `GRANT USAGE ON SCHEMA "SchemaSmith"` + `GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."CompletedMigrationScripts"` | `GRANT DELETE ON db.SchemaSmith_CompletedMigrationScripts` (with the reader/writer grant) | as MySQL |
| Deployment record | `GRANT SELECT, INSERT, UPDATE, DELETE ON SchemaSmith.DeploymentHistory` | `GRANT SELECT, INSERT, UPDATE, DELETE ON "SchemaSmith"."DeploymentHistory"` (with the schema `USAGE` above) | `GRANT DELETE ON db.SchemaSmith_DeploymentHistory` (with the reader/writer grant) | as MySQL |
| Unchanged-object stamp (object scripts only) | `GRANT SELECT, INSERT, DELETE ON SchemaSmith.ScriptStamp` | `GRANT USAGE ON SCHEMA "SchemaSmith"` + `GRANT SELECT, INSERT, DELETE ON "SchemaSmith"."ScriptStamp"` | `GRANT DELETE ON db.SchemaSmith_ScriptStamp` (with the reader/writer grant) | as MySQL |
