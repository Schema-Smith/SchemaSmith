# DataTongs Reference

Lookup tables, configuration rows, seed data -- every database has reference data that needs to travel with the schema. DataTongs grips that data from a live database and produces synchronization scripts that bring it into any target. Point it at a source, list the tables you care about, and it produces one SQL file per table -- ready to drop into a schema package's `Table Data` folder. By default each script reads its rows through a `{{<table>.tabledata}}` content token that SchemaQuench resolves from the template at deploy; with `ShouldCast:TokenizeScripts` set to `false` the rows are embedded instead, and the script runs directly against any compatible instance.

DataTongs supports **SQL Server**, **PostgreSQL**, **MySQL**, and **MariaDB**. The script syntax adapts per platform: SQL Server uses `MERGE`, and so does PostgreSQL from 15 (an `UPDATE` plus an `INSERT ... WHERE NOT EXISTS` below it), while MySQL and MariaDB, which have no `MERGE`, use an `UPDATE` and an `INSERT ... WHERE NOT EXISTS` (and a separate `DELETE` when delete sync is enabled). See [Generated Script Anatomy](#generated-script-anatomy). The configuration shape and the workflow are identical across all four.

---

## Invocation

DataTongs ships as part of the SchemaSmith distribution — see the [Installation guide](../guide/installation.md) for how to get the binary on your PATH. Run it from the directory containing your `DataTongs.settings.json` configuration file:

```bash
DataTongs
```

To use a configuration file in a different location:

```bash
DataTongs --ConfigFile:path/to/DataTongs.settings.json
```

DataTongs reads configuration from multiple sources, merged in this precedence order (highest priority last):

1. **Configuration file** -- `DataTongs.settings.json` in the current working directory (or the file specified by `--ConfigFile`)
2. **User secrets** (debug builds only)
3. **Environment variables** with the `SmithySettings_` prefix
4. **Command-line switches** (highest precedence)

For the full list of CLI switches shared by all SchemaSmith tools, see the [Configuration Reference](configuration.md#cli-switch-format).

---

## Configuration Reference

A complete `DataTongs.settings.json`:

```json
{
  "Source": {
    "Server": "localhost",
    "Port": "",
    "User": "",
    "Password": "",
    "Database": "ReferenceData",
    "Platform": "SqlServer",
    "ConnectionProperties": {
      "TrustServerCertificate": "True"
    }
  },
  "ContentPath": "./Templates/Main/data",
  "ScriptPath":  "./Templates/Main/Table Data",
  "Tables": [
    { "Name": "dbo.Country",  "KeyColumns": "CountryCode" },
    { "Name": "dbo.Currency", "KeyColumns": "CurrencyCode", "Filter": "IsActive = 1" }
  ],
  "ShouldCast": {
    "DisableTriggers": false,
    "MergeUpdate": true,
    "MergeDelete": true
  }
}
```

### Source connection

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Source:Platform` | string | _(required, or its `Target:Platform` twin)_ | One of `"SqlServer"`, `"PostgreSQL"`, `"MySQL"`, or `"MariaDb"`. Selects the script generator. |
| `Source:Server` | string | _(required, or its `Target:Server` twin)_ | Database server hostname or IP. |
| `Source:Port` | string | platform default | TCP port. SQL Server `1433`, PostgreSQL `5432`, MySQL `3306`. |
| `Source:User` | string | _(empty)_ | Login username. SQL Server allows blank for Windows authentication. |
| `Source:Password` | string | _(empty)_ | Login password. |
| `Source:Database` | string | _(required)_ | Source database to extract data from. |
| `Source:ConnectionProperties` | object | `{}` | Arbitrary key-value pairs appended to the connection string. Platform-specific keys -- see the [Configuration Reference](configuration.md#connection-configuration). |

Each connection key falls back to its `Target:` twin when the `Source:` key is absent -- `Platform`, `Server`, `Port`, `User`, `Password`, `IntegratedSecurity`, and `ConnectionProperties` -- so one settings file can point SchemaQuench and DataTongs at the same server. `Source:CompatEncoding` falls back to `Target:CompatEncoding` the same way.

The `--ConnectionString` switch bypasses all `Source` settings and passes the provided value directly to the platform-appropriate driver. `Source:Platform` (or its `Target:Platform` twin) is still required so the right script generator is used.

A source below the [supported engine floor](engine-compatibility.md) is refused before anything is extracted, naming the detected version.

### Output paths

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `ScriptPath` | string | `"."` | Directory where the generated `Populate <schema>.<table>.sql` merge scripts are written. Created automatically if it doesn't exist. |
| `ContentPath` | string | `"."` | Directory where the sibling `.tabledata` files (raw JSON row data) are written. When `--ConfigureDataDelivery` is on, this path is also used to locate the enclosing template -- DataTongs walks upward from `ContentPath` looking for a `Template.json`. |
| `TemplatePath` | string | _(discovered)_ | The template directory the generated files belong to -- where `--ConfigureDataDelivery` finds the table JSON to update. Blank, DataTongs walks upward from `ContentPath` to the nearest directory holding a `Template.json`; the `--TemplatePath:<path>` switch overrides both. See [Template root discovery](#template-root-discovery). |

The typical placement inside a schema package is `ScriptPath` pointing at `Templates/<Name>/Table Data` and `ContentPath` pointing at `Templates/<Name>/data`. That layout makes the script files visible to SchemaQuench's `TableData` quench slot and the `.tabledata` files reachable from each table's `DataDelivery` block.

### Tables array

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `Name` | string | _(required)_ | Table name in `schema.table` format. If no schema prefix is given, the platform default is assumed (`dbo` on SQL Server, `public` on PostgreSQL, the connection database on MySQL). On MySQL and MariaDB a prefix names a database, and must be `Source:Database`: a table of another one is refused, exit code `2`, before anything is written. |
| `KeyColumns` | string | _(auto-detected)_ | Comma-separated column names for the row-matching key. When blank, auto-detected from the table's primary key or, on SQL Server and PostgreSQL, a unique index that covers the whole table: a filtered or partial unique index, or one with an expression key, is not used, and `INCLUDE` columns are not part of the key. On MySQL and MariaDB only the primary key is detected. In a column that can be NULL, a NULL matches a NULL (see [Key columns](#key-columns)). |
| `SelectColumns` | string | _(all columns)_ | Comma-separated column names to extract. When blank, every non-excluded column is extracted. Use to narrow extraction to a specific subset. A generated merge script then writes the selected columns and no others. Include the key columns, or the rows cannot be matched. On SQL Server and PostgreSQL an entry can be an expression with an alias. On MySQL and MariaDB each entry is the name of a column, and any other stops the table with exit code `2`. |
| `Filter` | string | _(empty)_ | SQL `WHERE` clause (without the `WHERE` keyword) to filter which rows are extracted. Also applied to the delete clause when `MergeDelete` is enabled. |
| `MergeType` | string | _(derived)_ | Per-table override for the `DataDelivery:MergeType` default. Values: `None`, `Insert`, `Insert/Update`, `Insert/Update/Delete`. When blank, derived from global `ShouldCast:MergeUpdate` + `ShouldCast:MergeDelete`. |

| `VariantName` | string | _(empty)_ | Used by `--ConfigureDataDelivery` only, and only when the table's `DataDelivery` is an array: names the one delivery in the array, by its `VariantName` (case-insensitive), that this extraction updates. Blank, an array is left untouched. It is not used, and not written, when `DataDelivery` is a single object or absent. See [What it does](#what-it-does). |

### Script generation flags (ShouldCast)

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `ShouldCast:OutputScripts` | bool | `true` | Generate merge scripts. When `false`, only `.tabledata` files are written. Also skipped, per table, when `--ConfigureDataDelivery` actually configured delivery for that table -- see [Delivery takes precedence over merge scripts](#delivery-takes-precedence-over-merge-scripts). |
| `ShouldCast:OutputContentFiles` | bool | `true` | Write raw data to sibling `.tabledata` content files. Set to `false` to skip writing content files (and, transitively, to skip `ConfigureDataDelivery` since the configurator needs a content file path to record). |
| `ShouldCast:DisableTriggers` | bool | `false` | **SQL Server and PostgreSQL.** The generated script turns the table's triggers off and puts each back as it was. Foreign keys and other constraints stay enforced. MySQL and MariaDB cannot disable a trigger, so there it has no effect. See [DisableTriggers](#disabletriggers). |
| `ShouldCast:MergeUpdate` | bool | `true` | Includes the update branch (matched rows whose data has changed). |
| `ShouldCast:MergeDelete` | bool | `false` | **Opt-in, because this branch deletes data.** Includes the delete branch (target rows missing from the source). SQL Server emits `WHEN NOT MATCHED BY SOURCE THEN DELETE` inside the `MERGE`, and so does PostgreSQL from a 17 or later source; from an older PostgreSQL source, and always on MySQL and MariaDB, the delete is a separate statement after the insert. See [MergeDelete](#mergedelete). |
| `ShouldCast:ConfigureDataDelivery` | bool | `false` | After extraction, write a `DataDelivery` block into each matching table's JSON file. See [--ConfigureDataDelivery](#--configuredatadelivery). |
| `ShouldCast:TokenizeScripts` | bool | `true` | **All source engines.** Embeds each table's extracted row data in the merge script as a `{{<table>.tabledata}}` content token instead of inline JSON/XML text, matching SchemaTongs' tokenization behavior. DataTongs wires the matching `ScriptTokens` entry automatically -- see [Content-file tokenization](#tokenizescripts). Set to `false` to inline the literal row data in generated scripts instead. |
| `ShouldCast:DeliveryEncoding` | string | `Json` (`Xml` from a SQL Server source older than 2017) | `Xml` extracts each table's content in the XML delivery encoding (the shape a SQL Server database below compatibility level 130 shreds natively; SchemaQuench also converts a `Json` delivery there at deploy time), on any source engine, and stamps `"ContentEncoding": "Xml"` on the configured `DataDelivery`. Also settable per run with `--DeliveryEncoding=Xml`. See [Delivery encoding](#delivery-encoding-xml-for-legacy-sql-server). **Not the same setting as `Source:CompatEncoding`** — see the next row. |
| `Source:CommandTimeoutSeconds` | int | `0` | How long one extraction command may run; `0` is no limit, and at most `2000000` (about 23 days). A large table's data is read in one command, so a limit shorter than that read fails the table. A command timeout set in `Source:ConnectionProperties` or a `--ConnectionString` takes precedence. |
| `Source:LockTimeoutSeconds` | int | `30` | The longest DataTongs waits for a table another session holds, 1--86400. Then the table fails, its error naming the setting (`Another session holds the table, and DataTongs stopped waiting for it within <n> seconds (Source:LockTimeoutSeconds). …`), nothing is written for it, the other tables go on, and the run exits `2`. A table the server returns no columns for ends the same way: its data file and merge script stay as they were. |
| `Source:CompatEncoding` | string | `auto` | SQL Server only. Forces the form of the catalog queries DataTongs builds its delivery script from — `legacy` uses the pre-`STRING_AGG` form a SQL Server 2008–2016 source needs, `modern` the current one. `auto` detects it. It changes how the script is built, not what it contains: the generated script and the content files come out the same either way. To produce a delivery a SQL Server 2008–2016 consumer can run, set `DeliveryEncoding` above to `Xml`. See [Forcing the encoding](engine-compatibility.md#forcing-the-encoding). |
| `ShouldCast:DisableRules` | bool | `false` | **PostgreSQL only.** The generated script turns the table's rewrite rules off and puts each back as it was. See [DisableRules](#disablerules). |
| `ShouldCast:UpdateDescendents` | bool | `true` | **PostgreSQL only.** When `false`, the generated `MERGE` uses `MERGE INTO ... ONLY`, which writes the table's own rows and not an inheritance child's. Leave it `true` for a partitioned table: it holds no rows of its own, so `ONLY` writes nothing there. Extraction reads a partitioned table's rows either way. |

For environment variable mapping, see [Configuration Reference -- Environment Variables](configuration.md#environment-variables). The `Tables` array can't be configured via environment variables -- use the JSON configuration file for table definitions.

---

## Generated Script Anatomy

What DataTongs writes to disk depends on the platform. The data extraction step is the same: query the source table in deterministic key order and serialize each row to JSON (or to XML, with the XML delivery encoding). The substitution into a sync script is platform-specific. The samples below show the inline form (`TokenizeScripts: false`, JSON encoding), with the rows embedded in the script; by default the literal is replaced by the table's `{{<table>.tabledata}}` content token, which SchemaQuench resolves from the template's `ScriptTokens` at deploy.

### Keys in the data

A merge script reads each key exactly as its column is spelled, upper and lower case included. DataTongs writes them that way, so this matters when you edit the data by hand. A key left out of a row means `NULL`, and a key that names no column is ignored.

SchemaQuench checks for a key that differs from a column only in case, such as `Name` for `name`, before it runs the script. It refuses the script with exit code `2`, names the key, the column and the file, and changes no row. A preview (`--WhatIf`) reports it too. It finds the columns in the `/*ss-content-keys:...*/` comment that DataTongs writes before the data, so leave that comment in place. The comment lists the columns as they were at extraction. After you rename a column, run DataTongs again instead of editing the script. The samples below leave the comment out.

The check does not reach a script without the comment, which is what earlier versions wrote, or a script you run in another tool. There, a misspelled key sets its column to `NULL` without an error.

SchemaQuench also refuses a merge script, in a deploy and in a preview, when its data is not a list of rows, or has a value for a column whose type a delivery cannot write or for a binary column that is not Base64, or has a row without its key. A preview leaves data with a `<*Query*>` token of the template to the deploy, because it does not run the query. The rules are those of a [content file](table-json.md#content-encoding). A script from an earlier version that compares a nullable key column with a plain `=` is refused too, but only when a row of its data has a NULL there: each run would store that row again. This includes the scripts that earlier versions of DataTongs wrote. It knows those by the lines that declare and read the data, so a script whose lines you rewrote is not checked. Generate it again to have it checked. A script you run yourself, in a query tool for example, is not checked at all.

### Times with a zone

Before a script's first statement, in a preview too, SchemaQuench looks for times with an offset, such as `2026-12-31T10:00:00+01:00`, that the target would not store as written. It goes by how the script reads the column, which follows the type of the source's column.

| Script from | For a target | What happens |
|---|---|---|
| SQL Server `DATETIME2`, in `Json` | any | Refused. |
| SQL Server `DATETIME`, `SMALLDATETIME`, in `Json` | any | Refused, a zero offset too: SQL Server cannot convert one. |
| SQL Server `DATETIMEOFFSET` | `DATETIME2` | A warning: the offset is left out. |
| SQL Server `DATETIMEOFFSET` | `DATETIME`, `SMALLDATETIME` | Refused, a zero offset too. |
| PostgreSQL `timestamp` | any | Refused. |
| PostgreSQL `timestamp with time zone` | `timestamp` | A warning, for a time in UTC too: what is stored is the moment in the deploying session's time zone. |
| MySQL, MariaDB `DATETIME`, `TIMESTAMP` | MariaDB, MySQL before 8.0.19 | Refused. |

- **Refused** is exit code `2`, and no row is changed. DataTongs writes no offset for a column without a time zone, so apart from `DATETIMEOFFSET` this is a value somebody put in. Take the offset off.
- **A warning** names the table and the column, and the script runs. Make the target's column one with a time zone, or generate the script from a column without one.
- **A zero offset** is UTC, as a `Z` is, and SQL Server stores the time without either. From a `timestamp with time zone` column into a `timestamp` one, PostgreSQL turns both into the deploying session's time zone like any other offset: a session in UTC stores a UTC time as written, and a session in another zone stores another time. In strict mode, MariaDB and MySQL before 8.0.19 refuse both in a script, and a later MySQL refuses a `Z`; the preview then fails too, with exit code `2`. DataTongs writes neither there.
- **MariaDB and MySQL before 8.0.19** refuse such a script themselves in strict mode, and the check only says so earlier. Without strict mode they would store the time and leave the offset out. A content file's delivery has [its own rule](table-json.md#datadelivery) there, which stores a `TIMESTAMP` as the moment it names.
- **MySQL from 8.0.19 on** reads the offset, and so does SQL Server out of `Xml`, where it stores the time in UTC. Neither is checked.
- **Not checked** is a column whose type the script does not show, as in one that was edited to read the column another way, or one that 2026.12.0 or earlier wrote on a MariaDB or MySQL old enough for it to read every value as text (MariaDB before 10.6, MySQL before 8.0.21, and some patches of later MariaDB lines). Generate such a script again with this release's DataTongs, and it is checked.

### SQL Server

SQL Server uses `MERGE` with `OPENJSON` to parse the embedded data. XML-encoded content is shredded with the XML data-type methods (`.nodes()` / `.value()`) instead, and a memory-optimized or append-only ledger target, which refuses `MERGE`, gets separate `UPDATE`, `INSERT` and `DELETE` statements (see [Special Type Handling](#special-type-handling)):

```sql
DECLARE @v_json NVARCHAR(MAX) = '[
{"CompanyName":"Speedy Express","Phone":"(503) 555-9831","ShipperID":1},
{"CompanyName":"United Package","Phone":"(503) 555-3199","ShipperID":2},
{"CompanyName":"Federal Shipping","Phone":"(503) 555-9931","ShipperID":3}
]';

BEGIN TRANSACTION;                                     -- if DisableTriggers
<turn off, by name, the triggers that are on>          -- if DisableTriggers
SET IDENTITY_INSERT [dbo].[Shippers] ON;               -- if identity column exists

MERGE INTO [dbo].[Shippers] AS Target
USING (
  SELECT [CompanyName],[Phone],[ShipperID]
    FROM OPENJSON(@v_json)
    WITH (
      [CompanyName] NVARCHAR(40),
      [Phone] NVARCHAR(24),
      [ShipperID] INT
    )
) AS Source
ON Source.[ShipperID] = Target.[ShipperID]

WHEN MATCHED AND (<change detection>) THEN             -- if MergeUpdate
  UPDATE SET
    [CompanyName] = Source.[CompanyName],
    [Phone] = Source.[Phone]

WHEN NOT MATCHED BY TARGET THEN
  INSERT ([CompanyName], [Phone], [ShipperID])
  VALUES (Source.[CompanyName], Source.[Phone], Source.[ShipperID])

WHEN NOT MATCHED BY SOURCE THEN                        -- if MergeDelete
  DELETE
;

SET IDENTITY_INSERT [dbo].[Shippers] OFF;              -- if identity column exists
<turn the same triggers back on>                       -- if DisableTriggers
COMMIT TRANSACTION;                                    -- if DisableTriggers
```

### PostgreSQL

PostgreSQL scripts are a `DO` block. The rows sit in a `JSON` variable and are read with `JSON_ARRAY_ELEMENTS`, each value cast to its column's type (XML-encoded content is read with `xmltable()` instead). The form follows the source's version, because DataTongs takes the server it extracts from as the stand-in for the one the script will run on:

- **From a 15 or later source:** a `MERGE`, shown below. A script extracted from 15 or later needs a 15 or later target.
- **From a 12-14 source:** an `UPDATE ... FROM` of the changed rows, then an `INSERT ... SELECT ... WHERE NOT EXISTS` for the new ones. It matches rows on the same NULL-safe key the `MERGE` uses and needs no unique constraint on the key columns.
- **Delete sync:** the `WHEN NOT MATCHED BY SOURCE THEN DELETE` clause is PostgreSQL 17 syntax, so it appears only in a script from a 17 or later source. From an older source the delete is a separate `DELETE ... WHERE NOT EXISTS` at the end of the block.

```sql
DO $SchemaSmithData$
DECLARE
  v_json JSON = '[
{"company_name":"Speedy Express","phone":"(503) 555-9831","shipper_id":1},
{"company_name":"United Package","phone":"(503) 555-3199","shipper_id":2}
]';
  nextval BIGINT;
BEGIN
<note the triggers that are on and their modes>        -- if DisableTriggers; the rules too if DisableRules
<turn those off, by name>                              -- if DisableTriggers or DisableRules
MERGE INTO "public"."shippers" AS "Target"
USING (
    WITH my_tables(arr) AS (VALUES(v_json::JSON))
    SELECT (elem ->> 'company_name')::character varying(40) AS "company_name",
           (elem ->> 'phone')::character varying(24) AS "phone",
           (elem ->> 'shipper_id')::smallint AS "shipper_id"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
) AS "Source"
ON "Source"."shipper_id" = "Target"."shipper_id"

WHEN MATCHED AND (<change detection>) THEN          -- if MergeUpdate
  UPDATE SET
        "company_name" = "Source"."company_name",
        "phone" = "Source"."phone"

 WHEN NOT MATCHED BY TARGET THEN                    -- BY TARGET only alongside the BY SOURCE clause
   INSERT ("company_name", "phone", "shipper_id")
   VALUES ("Source"."company_name", "Source"."phone", "Source"."shipper_id")

 WHEN NOT MATCHED BY SOURCE THEN                    -- if MergeDelete, from a 17 or later source
   DELETE
;
<check the table's deferred constraints>               -- if DisableTriggers or DisableRules
<turn the same ones back on, each in its mode>         -- if DisableTriggers or DisableRules
END $SchemaSmithData$ LANGUAGE plpgsql;
```

The block's dollar-quote tag is `$SchemaSmithData$`, numbered if a row's value contains it. An identity column adds `OVERRIDING ... VALUE` to the insert and resets its sequence with `SETVAL` at the end of the block. The `MERGE INTO ... ONLY` clause, used when `UpdateDescendents` is `false`, writes the table's own rows and not an inheritance child's; on a partitioned table, which holds none of its own, leave `UpdateDescendents` at `true`.

### MySQL

MySQL and MariaDB have no `MERGE` statement. The rows go into a `@json_data` session variable, and each statement reads them back with `JSON_TABLE`. Which statements there are follows `MergeUpdate` and `MergeDelete`:

- **`UPDATE`** (`MergeUpdate`) -- the rows whose key is in the data and whose values differ from it; a row already exactly as delivered is left out (see [MergeUpdate](#mergeupdate))
- **`INSERT ... WHERE NOT EXISTS`** (always) -- the rows whose key is not in the table
- **`DELETE`** (`MergeDelete`) -- the rows whose key is not in the data

```sql
SET @ss_saved_time_zone = @@SESSION.time_zone;
SET SESSION time_zone = '+00:00';
START TRANSACTION;
SET @json_data = '[{"shipper_id":1,"company_name":"Speedy Express","phone":"(503) 555-9831"},
{"shipper_id":2,"company_name":"United Package","phone":"(503) 555-3199"}]';

UPDATE JSON_TABLE(                                     -- if MergeUpdate
    @json_data,
    '$[*]' COLUMNS (
      `shipper_id` INT PATH '$.shipper_id' NULL ON EMPTY ERROR ON ERROR,
      `company_name` LONGTEXT CHARACTER SET utf8mb4 PATH '$.company_name' NULL ON EMPTY ERROR ON ERROR,
      `phone` LONGTEXT CHARACTER SET utf8mb4 PATH '$.phone' NULL ON EMPTY ERROR ON ERROR
    )
  ) AS jt
STRAIGHT_JOIN `shippers` Target
  ON Target.`shipper_id` = jt.`shipper_id`
 SET Target.`company_name` = jt.`company_name`,
    Target.`phone` = jt.`phone`
 WHERE NOT (<every column of Target equals jt>);

INSERT INTO `shippers` (`shipper_id`, `company_name`, `phone`)
SELECT jt.`shipper_id`, jt.`company_name`, jt.`phone`
FROM JSON_TABLE(<as above>) AS jt
WHERE NOT EXISTS (SELECT 1 FROM `shippers` Target WHERE Target.`shipper_id` = jt.`shipper_id`);

DELETE Target FROM `shippers` Target                   -- if MergeDelete
WHERE NOT EXISTS (
  SELECT 1 FROM JSON_TABLE(<as above>) AS jt
  WHERE Target.`shipper_id` = jt.`shipper_id`);
COMMIT;

SET SESSION time_zone = @ss_saved_time_zone;
```

Text is read whole and a value its type cannot hold is an error, so the table refuses what does not fit instead of storing part of it. On MariaDB, whose `JSON_TABLE` changes some values to fit without an error, a script also reads each such value as text and stores that. The script is one transaction, and when a statement in it fails, SchemaQuench rolls all of it back. If you run it by hand and it fails, run `ROLLBACK`.

> **Scripts from an earlier version:** a script that DataTongs 2026.12.0 or earlier generated keeps its old statements, and what they did wrong, until you generate it again. Generate it again if the table has a `BINARY` or `VARBINARY` key and deletes are on: the old one removes every row of such a table.

The script runs in the `+00:00` time zone it was extracted in, so `TIMESTAMP` values arrive unchanged, and puts the session's zone back afterwards. Tables are named without their database, so a script writes into the database it is deployed to, not the one the data came from.

The row source depends on the source's version. MariaDB 10.2-10.5 has no `JSON_TABLE`, so a script from one reads the rows with a recursive CTE instead, and when the rows are inlined a large table is delivered in chunks. MariaDB patches whose `JSON_TABLE` misreads strings get the same CTE. MySQL 5.7 has neither, so DataTongs writes no script for a 5.7 source and logs why; deliver data there with manual data scripts. A script from another source is refused on a 5.7 target, in a deploy and in a preview, before it runs. See [Engine Version Compatibility](engine-compatibility.md). MariaDB 10.2.13 cannot read a number written with an exponent (`1.5e10`) out of JSON, so there the script fails and stores nothing; write such a value without the exponent, or as a string, in the data.

---

## Table Configuration

### Table name

Specify tables in `schema.table` format. If you omit the schema, the platform default is assumed:

```jsonc
{ "Name": "dbo.Country" }                  // SQL Server: defaults to dbo
{ "Name": "config.feature_flags" }         // PostgreSQL: explicit schema
{ "Name": "Products" }                     // SQL Server: dbo.Products
```

DataTongs validates that each table exists in the source database before attempting extraction. Tables that don't exist are skipped with an error message.

### Key columns

Key columns define the row-matching predicate -- the `ON` clause on platforms that support `MERGE`, the unique-key match on MySQL.

**Auto-detection:** When `KeyColumns` is blank, DataTongs queries the table's indexes and selects the primary key if one exists. If there's no primary key, on SQL Server and PostgreSQL it falls back to a unique index that covers the whole table: a filtered or partial unique index, or one with an expression key, is not used, and `INCLUDE` columns are not part of the key. On MySQL and MariaDB only the primary key is detected. This handles the vast majority of tables without any manual configuration.

**Manual override:** When you specify `KeyColumns`, DataTongs uses your list instead of auto-detection. Separate multiple columns with commas:

```json
{ "Name": "dbo.OrderLine", "KeyColumns": "OrderID, LineNumber" }
```

**Nullable key columns:** In a key column that allows NULLs, a NULL matches a NULL, so a row whose key is NULL is found again. DataTongs reads from the table which columns allow them, whether you list the key or it is detected. For this entry, where `TargetCode` allows NULLs:

```json
{ "Name": "dbo.Mapping", "KeyColumns": "SourceCode, TargetCode" }
```

the generated `ON` clause on SQL Server is:

```sql
ON Source.[SourceCode] = Target.[SourceCode]
   AND (Source.[TargetCode] = Target.[TargetCode]
        OR (Source.[TargetCode] IS NULL AND Target.[TargetCode] IS NULL))
```

PostgreSQL compares such a column as `ARRAY["Source"."TargetCode"] = ARRAY["Target"."TargetCode"]`, which it can join by, and MySQL and MariaDB with `<=>`. A `*` before a column (`*TargetCode`) asks for the same comparison. Earlier releases needed it, and it is still accepted.

**No key available:** If a table has no key DataTongs can detect (see Auto-detection above) and no `KeyColumns` configured, DataTongs skips the table with an error message.

### Filter

The `Filter` field accepts a SQL `WHERE` clause (without the `WHERE` keyword). It controls two things:

1. **Which rows are extracted** from the source database
2. **Which target rows are eligible for deletion** when `MergeDelete` is enabled (every engine -- see [`MergeDelete`](#mergedelete) for the per-engine form)

```json
{ "Name": "dbo.FeatureFlags", "KeyColumns": "FlagName", "Filter": "IsActive = 1" }
```

This extracts only active flags and, if `MergeDelete` is on, only deletes active flags that no longer exist in the source. Inactive flags in the target are untouched.

---

## ShouldCast Options

### DisableTriggers

When enabled on SQL Server or PostgreSQL, each generated script turns off the table's triggers that are on, and turns the same ones back on afterwards in the mode they had. A trigger you keep disabled stays disabled. An error or a lost connection takes the change back, except on a SQL Server memory-optimized table, where a connection lost during the merge leaves the triggers off. Use this when the target table has audit or notification triggers whose side effects are undesirable during a bulk data refresh.

- **PostgreSQL:** the triggers PostgreSQL itself uses to enforce foreign keys and deferrable unique or exclusion constraints stay on, so a row they refuse is refused, and the role that owns the table can run the script. A script generated before this release runs `DISABLE TRIGGER ALL`, which turns those off too: it needs superuser on such a table and stores rows the constraints refuse. Generate it again. On PostgreSQL 12, turning off a partitioned table's row triggers still needs superuser, because each partition's copy of the trigger counts as an internal one.
- **MySQL and MariaDB:** neither engine can disable a trigger, so the setting has no effect and the table's triggers fire during the delivery.

The generated scripts are plain SQL files -- you can edit them to disable specific triggers rather than all of them when fine-grained control is needed.

### DisableRules

When enabled on PostgreSQL, each generated script turns off the table's rewrite rules that are on, and turns the same ones back on afterwards in the mode they had. A rule you keep disabled stays disabled. PostgreSQL 15 and 16 refuse `MERGE` on a table that has a rule, even one that is off, so a script generated from one of those servers uses an `UPDATE` and an `INSERT` in its place.

A script generated before this release from PostgreSQL 12 to 16 deletes rows after the triggers and rules are back on. SchemaQuench warns of one with `DisableTriggers` and `MergeDelete`, and refuses one with `DisableRules` and `MergeDelete` that turns a rule off. When the target is PostgreSQL 15 or 16, it refuses every script generated before this release that turns a rule off. Generate such a script again.

### MergeUpdate

When enabled, the script updates existing rows whose data has changed. When disabled, the script only inserts new rows and (if `MergeDelete` is on) deletes missing rows -- existing rows are left untouched regardless of whether their data differs.

On MySQL and MariaDB a row already present exactly as delivered is left out of the update. That matters for triggers: an update fires a row's `AFTER UPDATE` trigger even when it changes nothing (always on MySQL; on MariaDB from 10.11.17 and 11.4.11), so without this every redeploy of unchanged data would fire it for every row. Text is compared byte for byte, so a change that only a case-insensitive collation would call equal is still applied.

### MergeDelete

When enabled, the script deletes rows from the target that don't exist in the source data. When a `Filter` is configured, the delete clause respects the filter so that rows outside the filter are never removed. When disabled, the script only inserts and updates -- no rows are ever deleted from the target.

**Per-platform implementation:**

- **SQL Server:** The delete is a `WHEN NOT MATCHED BY SOURCE THEN DELETE` clause inside the same `MERGE` statement.
- **PostgreSQL:** The same clause, in a script from a 17 or later source. From an older source the delete is a separate `DELETE ... WHERE NOT EXISTS` inside the `DO` block, matching rows on the same key and honoring the same filter.
- **MySQL and MariaDB:** Because they have no `MERGE`, the delete is a statement of its own after the update and the insert, matching rows on the same key and honoring the same filter. (The retired `REPLACE INTO` idiom isn't used: it deletes and re-inserts every matched row, which breaks `ON DELETE RESTRICT` foreign keys.)

### Delivery scenarios

These settings compose into three practical patterns:

| Scenario | MergeUpdate | MergeDelete | Effect |
|----------|-------------|-------------|--------|
| **Full sync** | `true` | `true` | Insert missing, update changed, delete removed. Target matches source exactly. |
| **Add and update, no deletes** (default) | `true` | `false` | Insert missing, update changed, leave extra rows alone. Good when targets have environment-specific additions. |
| **Seed only** | `false` | `false` | Insert missing rows only. Existing rows untouched, nothing deleted. Good for seed data without overwriting local customizations. |

The demo products use insert+update with no deletes (`MergeDelete: false`) and `DisableTriggers: true`. They deliver data for every table, so if delete were enabled, any rows a user added while experimenting would be removed on the next deployment.

---

## Special Type Handling

DataTongs detects column types and applies the correct extraction and restoration strategy for each. The full set varies by platform; the highlights:

### SQL Server

- **Identity columns** -- detected automatically. The script wraps the merge with `SET IDENTITY_INSERT ON`/`OFF` and includes the identity in the `INSERT` clause but excludes it from `UPDATE SET`.
- **Computed columns** -- auto-excluded from extraction and all script sections.
- **Geography** -- full round-trip via WKT (`.ToString()`) plus the SRID captured separately.
- **Geometry** -- the same round-trip as geography: WKT plus the SRID captured separately.
- **HierarchyID** -- canonical string round-trip.
- **Vector** (SQL Server 2025) -- carried as its text form (`[0.1,0.2]`), which SQL Server writes exactly, so every float32 arrives with the bits it left with.
- **FLOAT / REAL** -- written as JSON numbers with every digit the value needs, so each arrives with the bits it left with.
- **XML / NTEXT / TEXT / IMAGE** -- mapped through the OPENJSON layer with type-appropriate cast for change detection.
- **ROWGUIDCOL columns** -- extracted and delivered like any other column, so a row keeps its GUID rather than taking a new one from the column's default.
- **Memory-optimized tables** -- SQL Server refuses `MERGE` on them, so delivery to one runs the same work as separate `UPDATE`, `INSERT` and `DELETE` statements. The result is the same.
- **Append-only ledger tables** (SQL Server 2022+) -- refuse `UPDATE` and `DELETE`, so delivery only inserts the rows the table lacks. Rows that differ from what is delivered, or that a delete would have removed, are left as they are and counted in a message naming the table.
- **Graph tables** (SQL Server 2017+) -- a node table's own columns are extracted and delivered, and the target assigns each row its `$node_id`. An edge table is skipped with a warning and the run exits `1`: its `$from_id` and `$to_id` name rows of other tables by internal id, which a delivery cannot translate.
- **Auto-excluded:** `sql_variant`, `rowversion` / `timestamp`. A warning is logged for each skipped column.

### PostgreSQL

- **Identity columns** -- handled via `OVERRIDING SYSTEM VALUE` where appropriate.
- **Generated columns** -- auto-excluded.
- **JSON / JSONB** -- preserved through the round-trip.
- **Arrays** -- extracted as PostgreSQL's own array literal, so multi-dimensional arrays, non-default lower bounds and elements containing commas or quotes round-trip unchanged.
- **PostGIS types** -- `geometry` and `geography` extracted as WKT with their SRID.
- **`point` / `polygon`** -- PostgreSQL's built-in geometric types, carried in their own text form; PostGIS is not required.
- **pgvector** -- `vector` carried as its text form, which pgvector writes exactly.
- **Extension types under any `search_path`** -- PostGIS's functions are called through the schema the extension lives in, and a column of an extension's type (PostGIS, pgvector, citext) is compared as text when deciding whether a row changed, so a delivery script runs the same whatever `search_path` the session has.
- **Auto-excluded with warning:** `tsvector`, `tsquery`, `money`, geometric types (`box`, `circle`, `line`, `lseg`, `path`), and user-defined composite types. These are skipped because their JSON representation can't reliably round-trip without manual intervention.

### MySQL

- **Auto-increment columns** -- handled at the `INSERT` level so explicit values can be carried.
- **Generated / virtual columns** -- auto-excluded.
- **Spatial types** -- extracted as WKT plus the SRID captured separately, so a value arrives in its own reference system.
- **Vector** (MySQL 9.0+, MariaDB 11.7+) -- carried as its raw bytes in base64, like a binary column. The engines' text form (`VECTOR_TO_STRING`, `VEC_ToText`) keeps six significant digits, which would change a stored float32; base64 keeps it exact.
- **TEXT / BLOB families** -- text is carried as a string, and binary as base64 that the script decodes with `FROM_BASE64`.
- **DECIMAL / NUMERIC** -- written as JSON strings (`"12345678901234567890.123456789012345678"`). MySQL reads a JSON number back as a double, so a value with more digits than a double holds would be rounded on delivery. A file that carries a decimal as a number -- one written by hand, by another tool or by an earlier DataTongs -- is converted the same way when SchemaQuench delivers it.
- **FLOAT / DOUBLE** -- on MySQL, written as JSON strings too (`"1.5"`): the JSON parser of MySQL 8.0 and 8.4 reads some numbers of 16 or 17 digits slightly wrong. SchemaQuench converts a file that carries them as numbers when it delivers it, but a script that reads its file through a token takes the file as it stands, so extract again for one of those. On MariaDB they are written as JSON numbers, with every digit the value needs.

When a column is excluded from extraction, DataTongs logs a warning naming the table, the column, and the underlying type so you know exactly what was skipped.

### MariaDB

MariaDB uses the MySQL delivery path with the same behaviors as above, except that DECIMAL / NUMERIC values are written as JSON numbers rather than strings. One operational difference: each table's delivery is sent to the server in one packet, so delivering a large table can exceed MariaDB's `max_allowed_packet` and fail with `Error submitting <N>MB packet; ensure 'max_allowed_packet' is greater than <N>MB`. Raise the server's `max_allowed_packet` (for example `--max-allowed-packet=64M`, or the equivalent in `my.cnf`) to accommodate your largest table's row set. A MariaDB 10.2–10.5 target, or a patch whose `JSON_TABLE` misreads strings, takes inlined rows in chunks of 50, but the chunks travel to the server in the same script, so the same limit applies.

---

## Source Query

DataTongs extracts data using a deterministic query. The exact form differs per platform (SQL Server uses `FOR JSON AUTO`, or `FOR XML PATH` when extracting the XML encoding, PostgreSQL uses `jsonb_agg(row_to_json(...))`, MySQL uses `JSON_OBJECT` aggregation), but the principles are the same:

- **Read-friendly hints** -- Where the platform supports a non-blocking read hint (`WITH (NOLOCK)` on SQL Server, no special hint needed on PostgreSQL, MySQL, or MariaDB), DataTongs uses it to avoid blocking production workloads. This is appropriate because DataTongs is extracting a snapshot of reference data, not transactional data requiring strict consistency.
- **Deterministic order** -- Results are ordered by the key columns to produce diff-friendly output. Run DataTongs twice against unchanged data and you get identical files.
- **Empty tables** -- When the query returns no data, DataTongs writes no merge script for that table, and `--ConfigureDataDelivery` writes it no `DataDelivery` block; with `OutputContentFiles` on it still writes the empty `.tabledata` file. This is deliberate: a delivery built from an empty extract would, under `MergeDelete`, empty that table on every target it deploys to. Once the table has rows, a later extraction configures it normally.
- **JSON nulls** -- The data file writes a stored JSON `null` and a SQL NULL the same way, so a JSON `null` stored in a nullable column is delivered as SQL NULL. On PostgreSQL, and on MySQL 8.0.21 and later, a NOT NULL JSON column refuses it and the delivery fails.
- **JSON values on PostgreSQL** -- A `json` or `jsonb` column's value arrives as the JSON it is: the string `"1"` stays a string, and so does `"null"`. A `json` column's spacing and line breaks can differ.
- **JSON values on MariaDB** -- A `JSON` column is text there, and keeps the spacing it was given. On 10.4.3 to 10.6.19, 10.7 to 10.11.9, 11.0 to 11.2.5, 11.3 to 11.4.3 and 11.5 to 11.6.1, SchemaQuench reads the content file another way, and a delivered object or array has a space after each colon and comma: `{"a": 1, "b": 2}`. Its keys and values are unchanged, and a row that is already there and differs only in spacing is not rewritten.
- **Strings on older MariaDB** -- Before 10.4.3 the server shows a `JSON` column as `LONGTEXT`, and DataTongs writes every value of it as a string of its text. SchemaQuench stores such a string as the JSON it holds, and a string that is not JSON text, as a file from another server has it, with its quotes: `"open"` arrives as `"open"`. A few strings from another server read as JSON text themselves and arrive as that value: `"1"` as a number, `"true"` as a boolean, `"null"` as a JSON `null`, `"{}"` as an object. Extract with `ShouldCast:DeliveryEncoding` set to `Xml` to carry those as strings.
- **Older files from MariaDB** -- DataTongs 2026.12.0 wrote each value of a `JSON` column on MariaDB 10.4, and of a text column with your own `json_valid` check on every MariaDB version, as a string of its text: `"{\"a\":1}"` instead of `{"a":1}`. Extract such a table again before you deliver it into an empty table, where the strings would be stored. Over rows that already hold the values, SchemaQuench leaves the values as they are and logs how many rows it left. The same rule has one limit on MariaDB: a value you change to the string of its own text (the number `1` to the string `"1"`) is counted in that line and not delivered; change it with a script.

---

## Output

### File naming

Each table produces one file:

```
Populate <schema>.<tablename>.sql
```

For example:

| Table | Output File |
|-------|-------------|
| `dbo.Country` | `Populate dbo.Country.sql` |
| `HumanResources.Department` | `Populate HumanResources.Department.sql` |
| `public.feature_flags` | `Populate public.feature_flags.sql` |
| `northwind.shippers` | `Populate northwind.shippers.sql` |

DataTongs also writes a sibling `.tabledata` file (the raw JSON row data) alongside each script, so the extracted content can be consumed by the declarative `DataDelivery` pipeline -- see [--ConfigureDataDelivery](#--configuredatadelivery). When `ShouldCast:OutputScripts` is `false`, the script files are skipped and only the `.tabledata` files are written.

Table and schema names containing characters that are illegal in file names are percent-encoded (see [Schema Packages -- Filesystem-Illegal Character Encoding](schema-packages.md#filesystem-illegal-character-encoding)).

Two tables whose names, or whose schemas' names, differ only in case (`"Target"` and `target` on PostgreSQL) would share one file where the file system ignores case, as on Windows and macOS. So would, on every system, two tables that read the same because of a dot in a name: table `b.c` in schema `a`, and table `c` in schema `a.b`. DataTongs then stops before it extracts anything, names them and exits with code `2`. Extract them in separate runs, each with a `ContentPath` and `ScriptPath` of its own.

### Output directory

Merge scripts are written to `ScriptPath` and `.tabledata` content files to `ContentPath`. Both directories are created automatically if they don't exist. The typical placement inside a schema package is `ScriptPath` pointing at the template's `Table Data` folder and `ContentPath` pointing at the template's `data` folder:

```json
{
  "ScriptPath":  "C:\\SchemaPackage\\Templates\\Main\\Table Data",
  "ContentPath": "C:\\SchemaPackage\\Templates\\Main\\data"
}
```

When the output lands inside a `Table Data` folder of a schema package, SchemaQuench picks it up automatically on the next deployment via the `TableData` quench slot. Reference data ships alongside schema, in the same package, in the same release.

### Exit code

A table that cannot be extracted does not stop the run: DataTongs logs it and moves on to the next table. The exit code then tells a pipeline whether every table made it:

| Code | Meaning |
|---|---|
| `0` | Every configured table was extracted. |
| `1` | Finished, but something was not fully produced: a table was skipped (it does not exist in the source, has no key columns, or its `KeyColumns` are malformed); a column was left out because its type cannot be delivered (`sql_variant` on SQL Server; `tsvector`, `money`, geometric and composite types on PostgreSQL), though a `rowversion` is generated by the target and does not count; a merge script was not written because the MySQL source is older than 8.0; or a script's data token could not be wired. |
| `2` | At least one table failed to extract, or the run was refused before it began, as for [two tables that would share a file](#file-naming). |

Each skipped or failed table is named, with the reason, in the progress log and in `DataTongs - Errors.log`. The run's summary counts them (`Skipped:`, `Failed:`, and `Incomplete:` for the columns, scripts and tokens that were not fully produced), and its last line before `DataTongs completed.` names the exit code and why. The full table of codes is in [Configuration -- Exit Codes](configuration.md#exit-codes).

---

## Change Detection

Nobody wants a script that updates every row just because it can. The update branch of the generated script fires only when the source row actually differs from the target row. DataTongs generates a type-aware comparison for every non-key, non-identity column.

For most columns:

```sql
NOT (Target.[Column] = Source.[Column]
     OR (Target.[Column] IS NULL AND Source.[Column] IS NULL))
```

This NULL-safe comparison treats two NULLs as equal (no update needed) and a NULL versus a non-NULL as different (update needed).

For special types -- geography, XML, large text/binary types -- the comparison is wrapped with the appropriate cast or normalization function (e.g., `.ToString()` for geography on SQL Server, `CAST(... AS NVARCHAR(MAX))` for XML and NTEXT).

On MySQL and MariaDB the `UPDATE` carries the same kind of filter: a row already present exactly as delivered is left out. The comparison is NULL-safe (`<=>`), and compares text byte for byte, JSON by value and a vector by its bytes.

This approach means running DataTongs twice against unchanged data produces a script that matches every row but updates none -- the script becomes a no-op for existing data. Diffs are clean. Reviews are honest.

---

## --ConfigureDataDelivery

DataTongs can do more than write scripts -- it can wire the extracted data straight into your schema package's declarative delivery pipeline. Pass `--ConfigureDataDelivery` and DataTongs writes a `DataDelivery` block into each matching table's JSON file after extracting the data.

```bash
DataTongs --ConfigureDataDelivery
DataTongs --ConfigureDataDelivery --TemplatePath:./Templates/Main
```

The switch can also be enabled via configuration:

```json
{
  "ShouldCast": { "ConfigureDataDelivery": true }
}
```

### What it does

For every table that produces output, DataTongs finds the file anywhere under the template's `Tables/` folder that declares the table by its `Schema` and `Name`, whatever the file is called, and writes (or overwrites) a `DataDelivery` block with:

| Property | Value |
|---|---|
| `ContentFile` | Path to the written `.tabledata` file, relative to the template root. |
| `MergeType` | Either the per-table `MergeType` from config, or a default derived from `ShouldCast:MergeUpdate` + `ShouldCast:MergeDelete` (see below). |
| `MatchColumns` | The per-table `KeyColumns`, if one was specified. Otherwise `MatchColumns` is left out, and SchemaQuench detects the key on the target at deploy, with the same logic that drives the generated script (see [Key columns](#key-columns)). |
| `MergeFilter` | The per-table `Filter`, if one was specified. |

| `Columns` | The comma-separated columns the content file was extracted with. Written on SQL Server, and on every engine with `Xml`, where the extracted data leaves out a column that is NULL in every row; this list is how delivery knows the column is there. Removed for Json on PostgreSQL, MySQL and MariaDB, whose data names every column. See [Schema Packages -- DataDelivery](table-json.md#datadelivery). |
| `MergeDisableTriggers` | Mirrors `ShouldCast:DisableTriggers`. |
| `MergeDisableRules` | **PostgreSQL.** Mirrors `ShouldCast:DisableRules`. |
| `MergeUpdateDescendents` | **PostgreSQL.** Mirrors `ShouldCast:UpdateDescendents` (default `true`). |
| `ContentEncoding` | `Xml` when extracting with `--DeliveryEncoding=Xml`, on any source engine (omitted for the default JSON). See [Delivery encoding](#delivery-encoding-xml-for-legacy-sql-server). |
| `TimeZone` | **MySQL, MariaDB.** `+00:00`: DataTongs extracts `TIMESTAMP` values in that zone, and delivery reads them back in it, so they arrive unchanged whatever zone either server runs in. Generated merge scripts set the same zone around their data and restore the session's zone after. |

Tables whose JSON file doesn't exist in the template are skipped with a warning. No file is created from scratch -- this tool configures existing tables, it doesn't scaffold new ones (use SchemaTongs for that).

**Arrays need a name.** If a table's `DataDelivery` is already an array -- hand-authored gating or environment variants, see [Schema Packages -- Multiple Deliveries](table-json.md#multiple-deliveries) -- `--ConfigureDataDelivery` updates one delivery in it: the one whose `VariantName` matches the `VariantName` on the table's `Tables[]` entry, compared case-insensitively. The other deliveries are not touched. The whole array is left untouched, with a warning that says why, when the `Tables[]` entry has no `VariantName`, when no delivery in the array carries that name, or when more than one does. Extraction never adds a delivery to an array. Configure the single-object form first, then hand-edit it into a gated array once you need per-target variants or additive slices.

### Default MergeType derivation

When a table's config doesn't set `MergeType` explicitly, the default is derived from the global `ShouldCast` flags:

| `MergeUpdate` | `MergeDelete` | Default `MergeType` |
|:---:|:---:|---|
| `true` | `true` | `Insert/Update/Delete` |
| `true` | `false` | `Insert/Update` |
| `false` | `true` | `Insert/Update/Delete` |
| `false` | `false` | `Insert` |

> **`MergeDelete` is tested first, so it is not subordinate to `MergeUpdate`.** This table used to read
> "`false` | any | `Insert`", which was wrong in the destructive direction: setting `MergeUpdate=false`
> to be conservative does NOT suppress the delete branch. Turn deletes off with `MergeDelete`, or set the
> table's `MergeType` explicitly -- a per-table `MergeType` always wins over the derived default.

A per-table `MergeType` on the `Tables[]` entry always wins over the derived default.

### Delivery takes precedence over merge scripts

`ShouldCast:OutputScripts` defaults to producing merge scripts, so with `--ConfigureDataDelivery` on, and without this rule, a table would get delivered twice -- once through the `DataDelivery` block, once through a generated merge script carrying the same rows. When delivery is actually configured for a table this run, DataTongs does not also emit that table's merge script.

The check is per table, not a global switch: `--ConfigureDataDelivery` can decline for an individual table (no file under `Tables/` declares it, or its `DataDelivery` is an authored array with no matching `VariantName`), and a table delivery never covered still gets its script normally. A table whose delivery genuinely was configured -- freshly written or already up to date -- is the only one that loses its script.

DataTongs logs this once at startup, not per table (the per-table `Updated data delivery config for <table>` message already covers the detail):

- If `OutputScripts` is left at its default, an informational line notes that scripts will be suppressed where delivery is configured.
- If `OutputScripts` is set to `true` explicitly alongside `--ConfigureDataDelivery`, that is contradictory configuration -- DataTongs still applies the precedence rule (delivery wins) but logs a warning instead of an info line, since the explicit setting is being overridden.

## Delivery encoding (XML for legacy SQL Server)

By default DataTongs extracts a table's data as a raw JSON array. On SQL Server, SchemaQuench delivers that with `OPENJSON`, which requires **SQL Server compatibility level 130** (SQL Server 2016+). On an older target (compatibility level 100--120) it converts the JSON to the XML shape at deploy time and delivers that, so a JSON package deploys there too. A value XML cannot hold (a control character, or a lone half of a surrogate pair, which a JSON file holds as its `\uXXXX` escape) cannot be converted: the deploy stops before it delivers anything, naming the table, the column and the character. That table's content is delivered as it is at compatibility level 130 or later. To ship the content already in the XML shape, so nothing is converted at deploy time, extract in the XML delivery encoding:

```bash
DataTongs --DeliveryEncoding=Xml
DataTongs --DeliveryEncoding=Xml --ConfigureDataDelivery
```

or in `DataTongs.settings.json`:

```json
{ "ShouldCast": { "DeliveryEncoding": "Xml" } }
```

With `Xml`, DataTongs writes each `.tabledata` file in the [XML delivery shape](table-json.md#content-encoding) -- `<rows><row><c n="Col">value</c>...</row></rows>`, with the database's native text forms (binary base64, geometry WKT + an SRID companion, ISO-8601 dates) and `NULL` columns omitted. A JSON column's value is written as its JSON text, quotes included: the string `"1"` is `<c n="Doc">"1"</c>` and the number is `<c n="Doc">1</c>`. When `--ConfigureDataDelivery` is on, it stamps `"ContentEncoding": "Xml"` on the reconciled `DataDelivery` entry so the extract → deploy round-trip works against a compatibility-level-100 database.

**A SQL Server source older than 2017 extracts XML by default.** The JSON extraction uses `FOR JSON` (2016) and `STRING_AGG` (2017), so with `DeliveryEncoding` unset, DataTongs extracts XML from SQL Server 2008 through 2016 and logs why. Setting `DeliveryEncoding` to `Json` against such a source stops the run with a message naming the setting.

**Available on every source engine.** SQL Server extracts XML natively. PostgreSQL, MySQL, and MariaDB have no native XML producer, so DataTongs extracts the engine's normal JSON and converts it to the identical shape above -- one delivery XML dialect regardless of source engine, not a per-engine variant. That parity is useful even when the deployment target is never SQL Server: the `.tabledata` file is a standalone artifact, and `Xml` is a reasonable choice whenever a downstream consumer -- a third-party system, a hand-off package -- wants XML rather than JSON, independent of whether SchemaSmith ever reads the file back.

**MySQL and MariaDB merge scripts cannot be tokenized with `Xml`.** A tokenized merge script reads its `.tabledata` file with `JSON_TABLE` when it is deployed, and that cannot read XML, so DataTongs refuses to write one. When every table gets a script (`OutputScripts` on, `ConfigureDataDelivery` off), the run is refused before anything is extracted, with a message naming both settings, and exits `2`. With `--ConfigureDataDelivery` only the tables whose delivery could not be configured need a script: each of those fails with that message after its content file is written, and the run exits `2`. Delivering it through `DataDelivery` (`--ConfigureDataDelivery`) works -- SchemaQuench converts the XML before delivering it -- and so does a script with `ShouldCast:TokenizeScripts` set to `false`, which carries the data converted inside it.

**A character XML cannot hold stops a table on `Xml`.** A character column on any engine can hold a control character such as `CHAR(1)`, and a SQL Server `nvarchar` value can also hold a lone half of a surrogate pair; XML has no way to write either (tab, line feed and carriage return are fine). Extracting such a table with `Xml` stops that table with a message naming the column and the character, writes nothing for it, and the run exits `2`. The `Json` encoding carries both exactly (a lone half is written as its `\uXXXX` escape), so extract that table with `Json` (from SQL Server, 2016 and later).

**Spatial values keep their reference system.** On every engine a geometry or geography value is extracted as WKT with its SRID beside it, as a `<col>.STSrid` companion in JSON and a `<c n="<col>.STSrid">` element in XML, and the delivery rebuilds the value in that reference system. A PostgreSQL, MySQL or MariaDB package extracted before 2.6 has no companion; its values arrive with SRID `0`, so extract it again. A table with a spatial column and another column named `<col>.STSrid` after it is refused by name, on extraction and on delivery, because the file cannot hold both; rename the column. All other column types (binary, dates, NULLs, and non-spatial columns) are fully portable in both JSON and XML.

### Template root discovery

`--ConfigureDataDelivery` needs to know where your template lives. It uses this precedence:

1. `--TemplatePath:<path>` CLI switch.
2. `TemplatePath` config key.
3. Auto-discovery: walk upward from `ContentPath` looking for the nearest directory containing a `Template.json`.

If nothing is found, DataTongs logs a warning and skips the configuration step -- extraction still completes normally.

### Typical workflow

1. Use SchemaTongs to extract your schema package (tables, procedures, folder structure).
2. Use DataTongs with `--ConfigureDataDelivery` to pull reference data and write the delivery blocks in one pass:

   ```json
   {
     "Source": { "Platform": "SqlServer", "Server": "prod", "Database": "AppMain" },
     "ContentPath": "./Templates/Main/data",
     "ScriptPath":  "./Templates/Main/Table Data",
     "ShouldCast": {
       "MergeUpdate": true,
       "MergeDelete": false,
       "DisableTriggers": true
     },
     "Tables": [
       { "Name": "dbo.Country" },
       { "Name": "dbo.Currency", "MergeType": "Insert" }
     ]
   }
   ```
3. Commit the generated `.tabledata` files and the updated table JSONs.
4. SchemaQuench deploys them in FK order via the [Table Data Delivery](schemaquench.md#table-data-delivery) step -- no hand-written merge scripts required.

See [Schema Packages -- DataDelivery](table-json.md#datadelivery) for the full property reference and the schema validation that catches misconfigurations at authoring time.

---

## Schema-Template Data Extraction

Schema templates need per-iteration data delivery -- each tenant gets the same reference data, scaffolded from a canonical source schema. DataTongs extracts data scoped to a single source schema and writes content files and merge scripts that use `{{SchemaName}}` as the destination schema reference, so SchemaQuench can resolve it per iteration at deploy time. The common use: extract seed data from a canonical tenant schema so every future onboarding starts from the same known state.

### Activation

Schema-template mode is detected by two signals -- both must be present:

1. **The target `Template.json` has a non-empty `SchemaIdentificationScript` field.** DataTongs walks up from `ContentPath` to find the nearest `Template.json`, then reads it for this field. A template is a schema template when this field exists and is non-empty.
2. **`Source:Schema` is set in `DataTongs.settings.json`.** This names the source schema DataTongs will extract data from.

When signal 1 is true and signal 2 is absent, DataTongs stops with an error:

```
Target template is a schema template (has SchemaIdentificationScript), but Source.Schema is not set in DataTongs.settings.json. Set Source.Schema to the name of the source schema you are extracting data from (typically a seed-tenant schema), or point DataTongs at a regular template instead.
```

When signal 1 is false and `Source:Schema` is set anyway, DataTongs logs a warning and proceeds in regular extraction mode -- `Source:Schema` is ignored.

Neither signal set means regular extraction behavior, unchanged.

### Source schema

Add `Schema` to the existing `Source` section in `DataTongs.settings.json`:

```json
{
  "Source": {
    "Server": "localhost",
    "Database": "TenantSeedDB",
    "Schema": "tenant_seed",
    "Platform": "SqlServer"
  },
  "ContentPath": "./Templates/TenantBody/Table Data",
  "ScriptPath":  "./Templates/TenantBody/Table Data",
  "Tables": [
    { "Name": "Customers", "KeyColumns": "CustomerID" },
    { "Name": "Plans" }
  ],
  "ShouldCast": {
    "OutputContentFiles": true,
    "ConfigureDataDelivery": true
  }
}
```

`Source:Schema` is a string naming the single source schema for this extraction run, bare or in the engine's delimiters (`tenant_seed`, `[tenant_seed]`, `"tenant_seed"`). All entries in the `Tables` array are resolved against this schema -- it is the only schema DataTongs touches in one schema-template run.

### Mode constraints

Schema-template mode enforces two requirements at startup, before any database connection is made:

**Unqualified table names.** Each `Tables[N].Name` must be an unqualified table name -- no schema prefix. The schema comes from `Source:Schema`, not from the individual table entry. A qualified name like `"tenant_seed.Customers"` is rejected:

```
Table names in schema-template mode must be unqualified. Tables[0].Name = "tenant_seed.Customers". Use "Customers" and let Source.Schema specify the source. Cross-schema data extraction (e.g., from dbo) goes in a separate DataTongs run targeting a regular template.
```

**No cross-schema data extraction in one run.** Schema-template mode produces content for one schema's tables. If you need data from both `{{SchemaName}}.Customers` and a shared `dbo.Plans` table, run DataTongs twice -- once in schema-template mode for the per-tenant tables, once in regular mode for the shared ones. Regular-mode scripts use literal schema names and land in the appropriate folder of a non-schema template.

`ConfigureDataDelivery` works in schema-template mode. The configurator writes a `DataDelivery` block into each matching table's JSON file but does not add a `Schema` field -- schema-template table files are schemaless by construction.

### Transformations

Schema-template mode changes the names and content of every output file:

| Output element | Regular mode | Schema-template mode |
|---|---|---|
| Merge script filename | `Populate <schema>.<table>.sql` | `Populate <table>.sql` |
| Content file filename | `<schema>.<table>.tabledata` | `<table>.tabledata` |
| Destination schema in merge body | Literal source schema name | `{{SchemaName}}` |
| Cross-schema refs in merge body | Preserved as-is | Preserved as-is |

The unqualified filenames match the naming convention for table JSON files in a schema template (`Tables/Customers.json`, not `Tables/dbo.Customers.json`). SchemaQuench resolves `{{SchemaName}}` to the active schema when it executes the merge script for each iteration.

### TokenizeScripts

`ShouldCast:TokenizeScripts` (default `true`, all four source engines -- `MergeScriptHelper` is the shared cross-platform helper, not a SQL-Server-specific one) controls how a table's extracted row data reaches the generated merge script:

- **Tokenized (default).** The script embeds a `{{<table>.tabledata}}` content-file token instead of the literal row data, matching SchemaTongs' external-file tokenization convention. DataTongs writes the matching `ScriptTokens` entry into `Template.json` automatically, alongside writing the `.tabledata` file -- a `<*File*>`-tagged, template-relative path pointing at the file it just wrote. Re-running extraction is idempotent: an already-correct entry is left untouched, and a key that already exists with a different, non-DataTongs value (a deliberate hand-authored override) is left alone with a warning rather than silently overwritten. This is the key/filename identity DataTongs relies on: the token key is always identical to the `.tabledata` filename stem, by construction, so the two can never drift apart.
  Token names are matched without case, so one template cannot hold tokens for two tables whose names differ only in case. DataTongs refuses to add the second, exit code `2`; extract one of the two tables with the setting off.
- **Inline (`false`).** The script embeds the literal extracted JSON/XML text directly, with no external token or `ScriptTokens` entry needed.

Outside a template nothing can declare the token, so there the scripts are written inline whatever the setting says, and the log says so. When DataTongs finds no `Template.json` above `ContentPath` and `TemplatePath` is not set, it is outside a template.

In schema-template mode, tokenization and the `{{SchemaName}}` destination-schema substitution are orthogonal and both apply: the content token is written unqualified (matching the unqualified `.tabledata` filename schema-template mode produces), and destination refs in the script body use `{{SchemaName}}`.

### Round-trip

Running DataTongs twice against the same source schema and data produces identical output files. The extraction query orders rows by key columns, content files are deterministic JSON, and the merge script body is generated from that fixed row order. Clean diffs, honest reviews -- running DataTongs on an unchanged source is a no-op for both the files and the deployed data.

### Current limitations

**Multi-schema extraction in one run.** Each DataTongs run in schema-template mode targets exactly one source schema. If a product's data spans multiple schemas (e.g., per-tenant tables in `{{SchemaName}}` and shared lookup tables in `dbo`), use two separate DataTongs runs -- one in schema-template mode for the per-tenant tables, one in regular mode for the shared schema. The two output directories land in different template folders and are managed independently.

---

## Related Documentation

- [Configuration Reference](configuration.md) -- Shared configuration system, CLI switches, environment variables
- [Schema Packages Reference](schema-packages.md) -- How `Table Data` scripts fit into a schema package
- [Schema Templates](schema-packages.md#schema-templates) -- `Template.json` field reference for schema-template configuration
- [Multi-Tenant Deployments](../guide/10-multi-tenant-deployments.md) -- Narrative walkthrough of the full schema-template workflow
- [Schema-Template Extraction](schematongs.md#schema-template-extraction) -- The SchemaTongs sibling section; users typically run both tools when migrating from hand-replicated schemas
- [SchemaQuench Reference](schemaquench.md) -- The tool that executes the generated scripts against target databases
- [Custom Properties](custom-properties.md) -- Attach team-defined metadata to the tables DataTongs round-trips
