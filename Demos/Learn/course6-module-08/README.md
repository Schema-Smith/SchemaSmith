# Course 6, Module 8 — Logins and grants in the package (lab)

Goal: keep an application's login, its read-only role and its grants in the package, beside the tables they
protect, and let every deploy hold them in place. You'll deploy the login with a password that never touches the
package, prove what the application can and can't do by connecting as it, take a grant away by hand, and watch the
next deploy put it back.

SchemaSmith doesn't model principals in JSON and SchemaTongs doesn't extract them: they carry credentials and differ
by environment. Three script slots that run on every deploy carry them instead:

| What | Scope | Where it goes |
| --- | --- | --- |
| Logins, server roles, role membership | The server | `Package/Server Principals/` (a product folder in the `Before` slot) |
| Database users, database roles, grants on a schema or database | Each database | `Templates/Main/Database Principals/` (a template folder in the `Setup` slot) |
| A grant on one procedure or function | Each database | `Templates/Main/After Scripts/01 Grants on routines [ALWAYS].sql` |

Each engine folder (`sqlserver/`, `postgres/`, `mysql/`, `mariadb/`) ships a small `Shop` package (four tables and
one procedure, or a function on PostgreSQL) and a `quench.settings.json` that targets its own database,
`shop_principals`, created if missing.

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH (`schemaquench --version` answers **2.8.0 or later**).

## Step 1: Look at the three slots

```bash
# from course6-module-08/<engine>
cat Package/Product.json
cat "Package/Server Principals/01 Logins and server roles.sql"
cat "Package/Templates/Main/Database Principals/01 Users, roles and grants.sql"
cat "Package/Templates/Main/After Scripts/01 Grants on routines [ALWAYS].sql"
```

`Product.json` declares the `Server Principals` folder with `"QuenchSlot": "Before"`: it runs on the server, ahead
of every database, on every deploy. `Template.json` declares `Database Principals` with `"QuenchSlot": "Setup"`: it
runs in each database on every deploy, before the first object, which is fine for a grant on a whole schema or
database because it doesn't need the tables yet. The grant on the routine needs the routine, so it lives in `After
Scripts`, and `[ALWAYS]` at the end of its file name makes it run every time instead of once.

Every statement checks before it creates (`IF NOT EXISTS`, `CREATE … IF NOT EXISTS`), and a `GRANT` that's already
in place changes nothing. That's what makes "run on every deploy" safe.

| | SQL Server | PostgreSQL | MySQL | MariaDB |
| --- | --- | --- | --- | --- |
| The login | `CREATE LOGIN` | `CREATE ROLE … LOGIN` | `CREATE USER IF NOT EXISTS` | `CREATE USER IF NOT EXISTS` |
| The reader role | a database role, in the `Setup` script | a server-wide role, in the `Before` script | a server-wide role, in the `Before` script | a server-wide role, in the `Before` script |
| Turning the role on at login | always on | always on | `SET DEFAULT ROLE … TO` | `SET DEFAULT ROLE … FOR` |
| Read access before the tables exist | `GRANT SELECT ON SCHEMA::dbo` | `ALTER DEFAULT PRIVILEGES … GRANT SELECT ON TABLES` | `GRANT SELECT ON <db>.*` | `GRANT SELECT ON <db>.*` |

## Step 2: Start clean

If you've run this lab before, drop what it created, as the admin:

```bash
# from course6-module-08
../lab-sql.sh sqlserver master "IF DB_ID('shop_principals') IS NOT NULL BEGIN ALTER DATABASE shop_principals SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE shop_principals; END; IF SUSER_ID('shop_app') IS NOT NULL DROP LOGIN shop_app; IF EXISTS (SELECT * FROM sys.server_principals WHERE [name] = 'shop_monitor') DROP SERVER ROLE shop_monitor;"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS shop_principals WITH (FORCE)"
../lab-sql.sh postgres postgres "DROP ROLE IF EXISTS shop_app"
../lab-sql.sh postgres postgres "DROP ROLE IF EXISTS shop_reader"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS shop_principals; DROP USER IF EXISTS 'shop_app'@'%'; DROP ROLE IF EXISTS 'shop_reader';"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS shop_principals; DROP USER IF EXISTS 'shop_app'@'%'; DROP ROLE IF EXISTS 'shop_reader';"
```

## Step 3: Deploy without the password

The login needs a password, and the password never goes in the package. `Product.json` declares an
`AppLoginPassword` token with an empty value, and the `Before` script uses `{{AppLoginPassword}}`. Deploy without
setting it:

```bash
# from course6-module-08/<engine>
schemaquench --ConfigFile:quench.settings.json        # exit 2
```

It stops before any script runs:

```
Invalid baseline for this release: product Shop's BaselineValidationScript did not return true: …
```

The product's `BaselineValidationScript` asks one question: does the login exist already, or is the password set?
Neither is true on a first deploy without it, so nothing runs. The check prints its own script with the token
unresolved, so the password is never in the log.

## Step 4: Deploy with it

Supply the password from the environment, the way a pipeline passes a secret:

```bash
# from course6-module-08/<engine>
SmithySettings_ScriptTokens__AppLoginPassword='Shop!App-Passw0rd' schemaquench --ConfigFile:quench.settings.json
```

Exit code `0`. The deploy created `shop_principals`, the login, the roles and the grants. In the log, the token is
masked because its name contains `Password`:

```
AppLoginPassword: ***
```

## Step 5: Connect as the application

`LAB_SQL_USER` and `LAB_SQL_PASSWORD` make `lab-sql.sh` connect as `shop_app` instead of the admin. It can read:

```bash
# from course6-module-08
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh sqlserver shop_principals "SELECT COUNT(*) FROM dbo.Customer"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh postgres shop_principals "SELECT COUNT(*) FROM public.customer"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mysql shop_principals "SELECT COUNT(*) FROM Customer"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mariadb shop_principals "SELECT COUNT(*) FROM Customer"
# → 0
```

It can run the routine:

```bash
# from course6-module-08
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh sqlserver shop_principals "EXEC dbo.GetCustomerOrders @CustomerId = 1"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh postgres shop_principals "SELECT COUNT(*) FROM public.get_customer_orders(1)"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mysql shop_principals "CALL GetCustomerOrders(1)"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mariadb shop_principals "CALL GetCustomerOrders(1)"
```

And it can't write:

```bash
# from course6-module-08
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh sqlserver shop_principals "INSERT dbo.Customer (CustomerId, Email, FullName) VALUES (1, 'a@b.c', 'A')"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh postgres shop_principals "INSERT INTO public.customer (customerid, email, fullname) VALUES (1, 'a@b.c', 'A')"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mysql shop_principals "INSERT INTO Customer (CustomerId, Email, FullName) VALUES (1, 'a@b.c', 'A')"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mariadb shop_principals "INSERT INTO Customer (CustomerId, Email, FullName) VALUES (1, 'a@b.c', 'A')"        # exit 1
```

```
The INSERT permission was denied on the object 'Customer'
permission denied for table customer
INSERT command denied to user 'shop_app'
```

(SQL Server, PostgreSQL, then MySQL and MariaDB.)

## Step 6: Deploy again, without the password

```bash
# from course6-module-08/<engine>
schemaquench --ConfigFile:quench.settings.json
```

Exit code `0`. The login exists, so the baseline check passes and the `Before` script's `IF NOT EXISTS` skips
the create: later deploys never need the secret. The other principal scripts run too, find everything in place, and
change nothing.

## Step 7: Take a grant away by hand

As the admin, revoke the application's right to run the routine:

```bash
# from course6-module-08
../lab-sql.sh sqlserver shop_principals "REVOKE EXECUTE ON dbo.GetCustomerOrders FROM shop_reader"
../lab-sql.sh postgres shop_principals "REVOKE EXECUTE ON FUNCTION public.get_customer_orders(int) FROM shop_reader"
../lab-sql.sh mysql shop_principals "REVOKE EXECUTE ON PROCEDURE shop_principals.GetCustomerOrders FROM 'shop_reader'"
../lab-sql.sh mariadb shop_principals "REVOKE EXECUTE ON PROCEDURE shop_principals.GetCustomerOrders FROM 'shop_reader'"
```

Now the application can't run it:

```bash
# from course6-module-08
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh sqlserver shop_principals "EXEC dbo.GetCustomerOrders @CustomerId = 1"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh postgres shop_principals "SELECT COUNT(*) FROM public.get_customer_orders(1)"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mysql shop_principals "CALL GetCustomerOrders(1)"        # exit 1
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mariadb shop_principals "CALL GetCustomerOrders(1)"        # exit 1
```

A drift check doesn't notice, because principals aren't declared in the package, so a revoked grant isn't drift:

```bash
# from course6-module-08/<engine>
SmithySettings_KindleTheForge=false schemaquench --ConfigFile:quench.settings.json --Drift
```

Exit code `0`. (`KindleTheForge: false` makes the check read with the helpers the deploys already installed; MySQL and
MariaDB refuse a drift check that would have to install them, because it can't take them out again.) The next deploy is what puts the grant back.

## Step 8: Deploy, and the grant is back

```bash
# from course6-module-08/<engine>
schemaquench --ConfigFile:quench.settings.json
```

```bash
# from course6-module-08
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh sqlserver shop_principals "EXEC dbo.GetCustomerOrders @CustomerId = 1"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh postgres shop_principals "SELECT COUNT(*) FROM public.get_customer_orders(1)"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mysql shop_principals "CALL GetCustomerOrders(1)"
LAB_SQL_USER=shop_app LAB_SQL_PASSWORD='Shop!App-Passw0rd' ../lab-sql.sh mariadb shop_principals "CALL GetCustomerOrders(1)"
```

It runs again: the `[ALWAYS]` script granted `EXECUTE` back on the deploy.

## What this pattern doesn't do

- **It only adds.** Delete a `GRANT` line and the grant stays on every server it reached. To take a right away, add
  the `REVOKE` (or `DROP USER`, `DROP ROLE`) to the script, guarded so it can run again.
- **It doesn't change a password.** The login is created once and never touched again. Rotate passwords with your
  secret store's own process.
- **`--WriteDebugSql` writes the resolved script, password included.** Leave it off on a run that sets the password,
  or delete the files it writes.

## Clean up

```bash
# from course6-module-08
../lab-sql.sh sqlserver master "IF DB_ID('shop_principals') IS NOT NULL BEGIN ALTER DATABASE shop_principals SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE shop_principals; END; IF SUSER_ID('shop_app') IS NOT NULL DROP LOGIN shop_app; IF EXISTS (SELECT * FROM sys.server_principals WHERE [name] = 'shop_monitor') DROP SERVER ROLE shop_monitor;"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS shop_principals WITH (FORCE)"
../lab-sql.sh postgres postgres "DROP ROLE IF EXISTS shop_app"
../lab-sql.sh postgres postgres "DROP ROLE IF EXISTS shop_reader"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS shop_principals; DROP USER IF EXISTS 'shop_app'@'%'; DROP ROLE IF EXISTS 'shop_reader';"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS shop_principals; DROP USER IF EXISTS 'shop_app'@'%'; DROP ROLE IF EXISTS 'shop_reader';"
```

## The principle

Principals don't belong in the declared model, but they belong in the package. Put the server's pieces in a
product `Before` folder, each database's pieces in a template `Setup` folder, and routine grants in an `[ALWAYS]`
After script; write every statement to check before it creates; keep the password in the environment. Then every
deploy holds access where you declared it, and the one that follows a careless `REVOKE` puts it back.
