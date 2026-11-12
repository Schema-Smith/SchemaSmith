# Course 4, Recipe 12 — Staged rollouts: when the change is the data (lab)

**Goal:** split a table across a fleet of tenant databases **one maintenance window at a time**, when the change can't
be made by the deploy alone because it moves rows. `Customer` becomes two tables, `CustomerProfile` and
`CustomerAddress`, and a `Customer` view takes the old name so every reader keeps working. One tenant is converted by
hand, a new tenant arrives already converted, and the finished package converts the straggler itself.

[Recipe 11](../course4-recipe-11) staged an index, a change the deploy could make anywhere at any time. This one
can't be staged the same way: once `Customer` is a view, the rows have to be somewhere else first, and nothing in a
table declaration copies rows. The recipe is the same idea with one more part, a conversion script gated on the old
shape.

One deploy reaches every tenant: the template's `DatabaseIdentificationScript` returns every database whose name
starts with `cookbook_r12_t`. Each step is its own package folder in your engine's folder, `today/`, `staged/` and
`finished/`, chosen with `SmithySettings_SchemaPackagePath`.

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH. This recipe needs **2026.12.0** (`schemaquench --version`): on 2.8.0 a table whose
  `ShouldApplyExpression` is false still has its primary key applied on PostgreSQL, and on PostgreSQL, MySQL and
  MariaDB the drop-by-absence pass tries to drop the new `Customer` view as a table. Until 2026.12.0 is out, run it on
  a CLI built from `main`.

## Step 1: Create two tenants

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver master "IF DB_ID('cookbook_r12_t1') IS NOT NULL DROP DATABASE cookbook_r12_t1; IF DB_ID('cookbook_r12_t2') IS NOT NULL DROP DATABASE cookbook_r12_t2; IF DB_ID('cookbook_r12_t3') IS NOT NULL DROP DATABASE cookbook_r12_t3"
../lab-sql.sh sqlserver master "CREATE DATABASE cookbook_r12_t1; CREATE DATABASE cookbook_r12_t2"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t1"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t2"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh postgres postgres "CREATE DATABASE cookbook_r12_t1"
../lab-sql.sh postgres postgres "CREATE DATABASE cookbook_r12_t2"
../lab-sql.sh mysql information_schema "DROP DATABASE IF EXISTS cookbook_r12_t1; DROP DATABASE IF EXISTS cookbook_r12_t2; DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh mysql information_schema "CREATE DATABASE cookbook_r12_t1; CREATE DATABASE cookbook_r12_t2"
../lab-sql.sh mariadb information_schema "DROP DATABASE IF EXISTS cookbook_r12_t1; DROP DATABASE IF EXISTS cookbook_r12_t2; DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh mariadb information_schema "CREATE DATABASE cookbook_r12_t1; CREATE DATABASE cookbook_r12_t2"
```

## Step 2: Deploy today's shape, and give it customers

`today/` declares `Customer` as it is in production: an id, a name, an email, a street and a city.

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./today schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t1 "INSERT dbo.Customer (CustomerId, Name, Email, Street, City) VALUES (1, N'Ada', N'ada@example.com', N'12 Analytical Way', N'London'), (2, N'Grace', N'grace@example.com', N'1 Compiler Ct', N'Arlington')"
../lab-sql.sh sqlserver cookbook_r12_t2 "INSERT dbo.Customer (CustomerId, Name, Email, Street, City) VALUES (1, N'Ada', N'ada@example.com', N'12 Analytical Way', N'London'), (2, N'Grace', N'grace@example.com', N'1 Compiler Ct', N'Arlington')"
../lab-sql.sh postgres cookbook_r12_t1 "INSERT INTO public.customer (customerid, name, email, street, city) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
../lab-sql.sh postgres cookbook_r12_t2 "INSERT INTO public.customer (customerid, name, email, street, city) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
../lab-sql.sh mysql cookbook_r12_t1 "INSERT INTO Customer (CustomerId, Name, Email, Street, City) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
../lab-sql.sh mysql cookbook_r12_t2 "INSERT INTO Customer (CustomerId, Name, Email, Street, City) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
../lab-sql.sh mariadb cookbook_r12_t1 "INSERT INTO Customer (CustomerId, Name, Email, Street, City) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
../lab-sql.sh mariadb cookbook_r12_t2 "INSERT INTO Customer (CustomerId, Name, Email, Street, City) VALUES (1, 'Ada', 'ada@example.com', '12 Analytical Way', 'London'), (2, 'Grace', 'grace@example.com', '1 Compiler Ct', 'Arlington')"
```

## Step 3: Stage the split

`staged/` is the package for the weeks while tenants are converted one window at a time. Read it before you deploy
it. It has three parts.

**The new tables ship everywhere.** `CustomerProfile` (id, name, email) and `CustomerAddress` (id, street, city) have
no gate. Every tenant gets them, empty at first. An empty table costs nothing to create, and the conversion needs them
to be there.

**The old table is declared with the old-shape gate.** `Customer` is still in the package, so an unconverted tenant
keeps it exactly as it is, but it applies only where `Customer` is still a base table:

```json
"ShouldApplyExpression": "EXISTS (SELECT 1 FROM sys.tables WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo'))"
```

That's SQL Server. PostgreSQL asks `pg_tables`; MySQL and MariaDB ask `information_schema.tables` for
`table_type = 'BASE TABLE'`, since a view is in that list too.

**The view lives in a folder with the opposite gate.** The template's `ScriptFolders` adds `Customer View`, which
runs after the tables and only where `Customer` is *not* a base table:

```json
{ "FolderPath": "Customer View", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Views",
  "ShouldApplyExpression": "NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo'))" }
```

The script in it creates `Customer` as a view over the two new tables, so a query that reads `Customer` gets the same
columns either way. The two gates are each other's negation, so every tenant gets exactly one `Customer`: the table
where it hasn't been converted, the view where it has, and the view on a database that never had the table.

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./staged schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

Both tenants gain the two empty tables and keep their `Customer` table. Check what `Customer` is on each tenant; you'll
run these same lines after every step:

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t1 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t1 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t1 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t1 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → table
../lab-sql.sh sqlserver cookbook_r12_t2 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t2 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → table
```

## Step 4: A DBA converts one tenant, and a new tenant arrives

`t1` gets its window. The conversion copies the rows into the new tables, drops `Customer`, and creates the view in its
place. It's the same script the finished package will ship in Step 6, so run that file:

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t1 --file "sqlserver/finished/Templates/Main/Convert Customer/01-split-customer.sql"
../lab-sql.sh postgres cookbook_r12_t1 --file "postgres/finished/Templates/Main/Convert Customer/01-split-customer.sql"
../lab-sql.sh mysql cookbook_r12_t1 --file "mysql/finished/Templates/Main/Convert Customer/01-split-customer.sql"
../lab-sql.sh mariadb cookbook_r12_t1 --file "mariadb/finished/Templates/Main/Convert Customer/01-split-customer.sql"
```

On SQL Server and PostgreSQL the script is one transaction: the copy, the drop and the view commit together or not at
all. MySQL and MariaDB commit each DDL statement as it runs, so there it can't be one transaction. Their script copies
only rows that aren't copied yet, so if it stops part-way, running it again finishes the job.

Meanwhile a new customer signs up as tenant `t3`:

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver master "CREATE DATABASE cookbook_r12_t3"
../lab-sql.sh postgres postgres "CREATE DATABASE cookbook_r12_t3"
../lab-sql.sh mysql information_schema "CREATE DATABASE cookbook_r12_t3"
../lab-sql.sh mariadb information_schema "CREATE DATABASE cookbook_r12_t3"
```

## Step 5: Redeploy a mixed fleet

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./staged schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

Three tenants, three states, one package. `t1` keeps the view the DBA made: its `Customer` table declaration is gated
off, and the view folder's script runs. `t2` keeps its table. `t3` never had one, so it gets the new tables and the
view from the start and never needs converting.

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t1 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t1 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t1 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t1 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → view
../lab-sql.sh sqlserver cookbook_r12_t2 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t2 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → table
../lab-sql.sh sqlserver cookbook_r12_t3 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t3 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t3 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t3 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → view
```

And `t1`'s customers are all still there, now read through the view:

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t1 "SELECT COUNT(*) FROM dbo.Customer"
../lab-sql.sh postgres cookbook_r12_t1 "SELECT COUNT(*) FROM public.customer"
../lab-sql.sh mysql cookbook_r12_t1 "SELECT COUNT(*) FROM Customer"
../lab-sql.sh mariadb cookbook_r12_t1 "SELECT COUNT(*) FROM Customer"
# → 2
```

## Step 6: Finish the rollout

`finished/` is the package once the split is the only shape: the two tables, the view folder, and no `Customer`
table. One straggler, `t2`, still has the old table. Recipe 11 could leave a straggler for the deploy to fix, because
the deploy can rebuild an index. Here it can't: nothing in a table declaration moves rows. So `finished/` ships the
conversion itself, as a `Before` folder with the old-shape gate:

```json
{ "FolderPath": "Convert Customer", "QuenchSlot": "Before",
  "ShouldApplyExpression": "EXISTS (SELECT 1 FROM sys.tables WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo'))" }
```

A `Before` script runs before the tables are compared. Where `Customer` is already a view, the gate is false and the
folder is skipped. Preview it first:

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./finished SmithySettings_WhatIfONLY=true schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

`t1` and `t3` log `Skipping folder 'Convert Customer' … ShouldApplyExpression evaluated false`. `t2` logs
`Would APPLY: …\Convert Customer\01-split-customer.sql`, and then something that looks alarming:

```
RAISERROR('  Dropping table [dbo].[Customer]', 10, 100) WITH NOWAIT;
IF OBJECT_ID(N'[dbo].[Customer]') IS NOT NULL DROP TABLE [dbo].[Customer];
WARNING: [localhost,11433].[cookbook_r12_t2] Destructive change: table dbo.Customer dropped (about 2 rows). Name it in AcceptDestructive to record it as intended.
```

That's SQL Server. The preview doesn't run `Before` scripts, so it plans against `t2` as it is now: a `Customer` table
the package no longer declares, which `DropTablesRemovedFromProduct` (on by default) would drop, rows and all. In the
real deploy the conversion runs first and the table is gone before the tables are compared, so nothing is dropped. The
warning is still worth reading, because it's exactly what would happen if `finished/` left out the conversion folder:
`t2`'s customers dropped with the table. Remove an old table from a package only once every database is either
converted or carries the script that converts it. Deploy:

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./finished schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver cookbook_r12_t2 "SELECT CASE type WHEN 'U' THEN 'table' WHEN 'V' THEN 'view' END FROM sys.objects WHERE name = 'Customer' AND schema_id = SCHEMA_ID('dbo')"
../lab-sql.sh postgres cookbook_r12_t2 "SELECT CASE WHEN to_regclass('public.customer') IS NULL THEN NULL WHEN EXISTS (SELECT 1 FROM pg_views WHERE schemaname = 'public' AND viewname = 'customer') THEN 'view' ELSE 'table' END"
../lab-sql.sh mysql cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
../lab-sql.sh mariadb cookbook_r12_t2 "SELECT CASE table_type WHEN 'BASE TABLE' THEN 'table' ELSE 'view' END FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'Customer'"
# → view
../lab-sql.sh sqlserver cookbook_r12_t2 "SELECT COUNT(*) FROM dbo.Customer"
../lab-sql.sh postgres cookbook_r12_t2 "SELECT COUNT(*) FROM public.customer"
../lab-sql.sh mysql cookbook_r12_t2 "SELECT COUNT(*) FROM Customer"
../lab-sql.sh mariadb cookbook_r12_t2 "SELECT COUNT(*) FROM Customer"
# → 2
```

The straggler is converted and its customers came with it. Deploy `finished/` once more and nothing changes: now
`Customer` is a view everywhere, so the conversion's gate is false on every tenant.

```bash
# from course4-recipe-12/<engine>
SmithySettings_SchemaPackagePath=./finished schemaquench --ConfigFile:rollout.settings.json
# exit 0
```

## Clean up

```bash
# from course4-recipe-12
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS cookbook_r12_t1; DROP DATABASE IF EXISTS cookbook_r12_t2; DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t1"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t2"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh mysql information_schema "DROP DATABASE IF EXISTS cookbook_r12_t1; DROP DATABASE IF EXISTS cookbook_r12_t2; DROP DATABASE IF EXISTS cookbook_r12_t3"
../lab-sql.sh mariadb information_schema "DROP DATABASE IF EXISTS cookbook_r12_t1; DROP DATABASE IF EXISTS cookbook_r12_t2; DROP DATABASE IF EXISTS cookbook_r12_t3"
```

## The principle

A staged rollout declares every shape a database can be in and gates each one on what is deployed, so a deploy in
the middle of the rollout leaves every database as it is. When the change is a structure the deploy can build, the
finished definition converts the stragglers by itself. When the change moves data, the deploy can't, so the finished
package carries the conversion, gated on the old shape, and the old table leaves the package in the same release.
