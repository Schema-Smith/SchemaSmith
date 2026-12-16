# Logins, users and permissions from script slots

SchemaSmith declares the schema. It doesn't declare who may use it: logins, users, roles and grants are left to
you, because they carry credentials and differ by environment. This demo shows the pattern that keeps them in
the package anyway, as idempotent scripts in two slots that run on every deploy. SQL Server, PostgreSQL, MySQL
and MariaDB.

Each engine folder holds a small `Shop` package (four tables and one procedure or function) and a
`quench.settings.json` aimed at the [Learn sandbox](../Learn/docker). Point the settings at a server of your own
if you prefer; the deploy user needs the rights to create logins and roles.

## Where each piece goes

| What | Scope | Slot | File |
| --- | --- | --- | --- |
| Logins, server roles, role membership | Server | Product `Before` folder (`Server Principals`) | `Package/Server Principals/01 Logins and server roles.sql` |
| Database users, database roles, grants on a schema or database | Each database | Template `Setup` folder (`Database Principals`) | `Package/Templates/Main/Database Principals/01 Users, roles and grants.sql` |
| Grants on one routine | Each database | Template `After Scripts`, with `[ALWAYS]` at the end of the file name | `Package/Templates/Main/After Scripts/01 Grants on routines [ALWAYS].sql` |

- **Product `Before`** scripts run on the server before any template, on every deploy (`Product.json` declares the
  folder with `"QuenchSlot": "Before"`).
- **Template `Setup`** scripts run in each database on every deploy, before the first object. A grant on a
  schema (SQL Server), a database (MySQL, MariaDB) or the schema's default privileges (PostgreSQL) works here
  because it doesn't need the tables to exist yet.
- **A grant on one routine** needs the routine. `After` scripts run once the objects exist, but they are run-once
  migrations, so the file name ends in `[ALWAYS]` to make it run every time. The marker has to be the last thing
  before `.sql`: a file named `[ALWAYS] 01 Grants.sql` is a run-once script, runs on the first deploy, and is
  skipped after that.

Every script checks before it creates (`IF NOT EXISTS`, `CREATE … IF NOT EXISTS`, `pg_has_role`), and a `GRANT`
that's already in place changes nothing, so a deploy that finds everything there leaves it alone. A deploy that
finds a grant missing puts it back.

## The password never goes in the package

`Product.json` declares an `AppLoginPassword` token with an empty value. The deploy that creates the login sets it
from the environment:

```bash
SmithySettings_ScriptTokens__AppLoginPassword='<a strong password>' \
  schemaquench --ConfigFile:quench.settings.json
```

The token's name contains `Password`, so the deploy logs it as `AppLoginPassword: ***`. Once the login exists the
scripts don't read the token, so later deploys run without it. A first deploy that forgets it stops before any
script runs, because `BaselineValidationScript` asks "does the login exist, or is the password set?":

```
ERROR: FAILED: Invalid baseline for this release: product PrincipalsDemo's BaselineValidationScript did not return true: SELECT CAST(CASE WHEN EXISTS (SELECT * FROM sys.server_principals WHERE [name] = N'shop_app') OR N'{{AppLoginPassword}}' <> N'' THEN 1 ELSE 0 END AS BIT)
```

That is SQL Server's; each engine quotes its own script, as written, with the token unresolved. In this package it means the password is missing. Keep single quotes out of the
password, since the scripts place it inside a string literal.

## Run it

From an engine folder (`SqlServer`, `PostgreSQL`, `MySQL` or `MariaDB`):

```bash
# 1. Without the password: stops at the baseline check, exit 2
schemaquench --ConfigFile:quench.settings.json

# 2. With it: creates the database principals_demo, the login, the roles, the grants; exit 0
SmithySettings_ScriptTokens__AppLoginPassword='Shop!App-Passw0rd' \
  schemaquench --ConfigFile:quench.settings.json

# 3. Again, without the password: finds everything in place; exit 0
schemaquench --ConfigFile:quench.settings.json
```

Then connect as `shop_app`. It can read every table and run the procedure, and it can't write:

| Engine | Try | Result |
| --- | --- | --- |
| SQL Server | `INSERT dbo.Customer …` | `The INSERT permission was denied on the object 'Customer'` |
| PostgreSQL | `INSERT INTO customer …` | `permission denied for table customer` |
| MySQL | `INSERT INTO Customer …` | `INSERT command denied to user 'shop_app'…` |
| MariaDB | `INSERT INTO Customer …` | `INSERT command denied to user 'shop_app'…` |

Now take a grant away by hand, as an admin, and deploy again:

| Engine | Revoke |
| --- | --- |
| SQL Server | `REVOKE EXECUTE ON dbo.GetCustomerOrders FROM shop_reader;` |
| PostgreSQL | `REVOKE EXECUTE ON FUNCTION get_customer_orders(int) FROM shop_reader;` |
| MySQL, MariaDB | `REVOKE EXECUTE ON PROCEDURE principals_demo.GetCustomerOrders FROM 'shop_reader';` |

Between the revoke and the deploy, `shop_app` gets `EXECUTE permission was denied` (or `permission denied for
function`, or `execute command denied`). After step 3 runs again, the routine works: the `[ALWAYS]` script put the
grant back.

## What each engine calls things

| | SQL Server | PostgreSQL | MySQL | MariaDB |
| --- | --- | --- | --- | --- |
| The login | `CREATE LOGIN` | `CREATE ROLE … LOGIN` | `CREATE USER 'shop_app'@'%'` | `CREATE USER 'shop_app'@'%'` |
| A server-level right | server role `shop_monitor` with `VIEW SERVER STATE` | built-in role `pg_monitor` | `GRANT PROCESS ON *.*` | `GRANT PROCESS ON *.*` |
| The reader role | database role `shop_reader` | role `shop_reader` (server-wide) | role `shop_reader` (server-wide) | role `shop_reader` (server-wide) |
| Turning the role on at login | always on | always on (inherit) | `SET DEFAULT ROLE 'shop_reader' TO 'shop_app'@'%'` | `SET DEFAULT ROLE 'shop_reader' FOR 'shop_app'@'%'` |
| Read access before the tables exist | `GRANT SELECT ON SCHEMA::dbo` | `ALTER DEFAULT PRIVILEGES … GRANT SELECT ON TABLES` | `GRANT SELECT ON <db>.*` | `GRANT SELECT ON <db>.*` |

On PostgreSQL, MySQL and MariaDB a role is a server object, so the database script only grants to it. MySQL and
MariaDB take no expression in `GRANT`, so the database-scope grant is built from `DATABASE()` and run as a
prepared statement; PostgreSQL does the same for `GRANT CONNECT ON DATABASE` with `current_database()`.
PostgreSQL makes a new function executable by everyone, so the `[ALWAYS]` script revokes that from `PUBLIC`
before granting to `shop_reader`.

## What this pattern doesn't do

- **It only adds.** Delete a `GRANT` line and the grant stays on every server it reached. To take a right away, add
  the `REVOKE` (or `DROP USER`, `DROP ROLE`) to the script, and guard it so it can run again.
- **It doesn't change a password.** The login script creates the login once and never touches it again. Rotate
  passwords with your secret store's own process.
- **A drift check doesn't see it.** `--Drift` compares what the package declares; principals aren't declared, so a
  revoked grant isn't drift. The next deploy is what puts it back.
- **`--WriteDebugSql` writes the resolved script, password included.** Leave it off on a run that sets the
  password, or delete the files it writes.

## Clean up

As an admin on each engine you used:

| Engine | Statements |
| --- | --- |
| SQL Server | `ALTER DATABASE principals_demo SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE principals_demo; DROP LOGIN shop_app; DROP SERVER ROLE shop_monitor;` |
| PostgreSQL | `DROP DATABASE principals_demo WITH (FORCE); DROP ROLE shop_app; DROP ROLE shop_reader;` (each its own statement) |
| MySQL, MariaDB | `DROP DATABASE principals_demo; DROP USER 'shop_app'@'%'; DROP ROLE 'shop_reader';` |
