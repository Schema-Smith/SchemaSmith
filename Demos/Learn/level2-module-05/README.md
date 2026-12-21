# Course 2, Module 5 — Data delivery: ship the rows too (lab)

Goal: deliver **reference data** alongside your schema, idempotently, and see the three tools come
together. You'll attach a `DataDelivery` block to an `IsoCurrency` lookup table, deploy it so the rows
MERGE in, edit a row and re-deploy to watch the update land without duplicating, and finally use
**DataTongs** to cast the live data back out into a content file.

Data delivery declares the rows that belong with a table right in the package:

- **`DataDelivery.ContentFile`** points at a `.tabledata` JSON array of rows (under `data/` at the
  template root).
- **`DataDelivery.MergeType`** chooses how rows reconcile: `Insert` (add missing), `Insert/Update`
  (add + update changed), or `Insert/Update/Delete` (full sync — also deletes rows not in the file).
- **`DataDelivery.MatchColumns`** is the key SchemaSmith matches on to tell "already there" from "new".

SchemaQuench delivers the data on every quench by MERGEing the content file into the table — the same
declarative, idempotent model it uses for schema.

Each engine folder (`sqlserver/`, `postgres/`, `mysql/`, `mariadb/`) ships the full `Package/`, a
`deploy.settings.json`, and a `tongs.settings.json` (for the DataTongs step).

## Before you start

> **Engine floor:** on your own server this lab needs **SQL Server 2016+** or **MySQL 8.0+** — it uses automatic data delivery, which needs `OPENJSON` / `JSON_TABLE`. PostgreSQL and MariaDB run it at any supported version. The Docker sandbox is already above the floor.

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH (`schemaquench --version` reports `SchemaQuench - Version: 2.7.0.0` or later;
  `datatongs --version` is available too).

## Step 1: Look at the delivery declaration

Open `<engine>/Package/Templates/Main/Tables/…IsoCurrency.json` (SQL Server shown):

```bash
# from level2-module-05/<engine>
cat Package/Templates/Main/Tables/*.json
```

```json
"DataDelivery": {
  "ContentFile": "data/dbo.IsoCurrency.tabledata",
  "MergeType": "Insert/Update",
  "MatchColumns": "Code"
}
```

and the content file it points at, `Templates/Main/data/dbo.IsoCurrency.tabledata` — a JSON array of
five currency rows. That's the entire data-delivery surface: a block on the table, a file of rows.

## Step 2: Deploy — the rows ride in with the schema

```bash
# from level2-module-05/<engine>
schemaquench --ConfigFile:deploy.settings.json
```

```
[localhost,11433].[learn]         Adding new table [dbo].[IsoCurrency]
[localhost,11433].[learn]   Delivering table data
[localhost,11433].[learn]     Delivering dbo.IsoCurrency
[localhost,11433].[learn] Successfully Quenched
```

One run created the table and delivered its rows. (SQL Server shown. PostgreSQL logs
`Delivering public.isocurrency`; MySQL and MariaDB log `Delivering IsoCurrency`.)

## Step 3: Verify, and prove idempotency

Your engine's line prints `5`:

```bash
# from level2-module-05
../lab-sql.sh sqlserver learn "SELECT COUNT(*) FROM dbo.IsoCurrency"
../lab-sql.sh postgres learn "SELECT count(*) FROM public.isocurrency"
../lab-sql.sh mysql learn "SELECT COUNT(*) FROM IsoCurrency"
../lab-sql.sh mariadb learn "SELECT COUNT(*) FROM IsoCurrency"
```

Five rows. Run `schemaquench` again — still five. Delivery MERGEs declared rows against what's there,
so an unchanged row is a no-op. No duplicates, no PK errors.

## Step 4: Edit a row, re-deploy — watch Insert/Update

Change one row in the content file — `JPY` from `Yen` to `Japanese Yen`. The file is
`<engine>/Package/Templates/Main/data/` (`dbo.IsoCurrency.tabledata`, `public.isocurrency.tabledata`,
or `IsoCurrency.tabledata`); on the `JPY` row, set `CurrencyName` (`currency_name` on PostgreSQL) to
`Japanese Yen`. On SQL Server the row becomes:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" "<engine>/Package/Templates/Main/data/*.tabledata" set "[Code=JPY].CurrencyName" '"Japanese Yen"' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" "<engine>/Package/Templates/Main/data/*.tabledata" set "[code=JPY].currency_name" '"Japanese Yen"' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" "<engine>/Package/Templates/Main/data/*.tabledata" set "[Code=JPY].CurrencyName" '"Japanese Yen"' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" "<engine>/Package/Templates/Main/data/*.tabledata" set "[Code=JPY].CurrencyName" '"Japanese Yen"' -->
```json
{"Code":"JPY","CurrencyName":"Japanese Yen","IsoNumber":392},
```

Then re-deploy:

```bash
# from level2-module-05/<engine>
schemaquench --ConfigFile:deploy.settings.json
```

Read the row back — your engine's line prints `JPY` and `Japanese Yen`:

```bash
# from level2-module-05
../lab-sql.sh sqlserver learn "SELECT Code, CurrencyName FROM dbo.IsoCurrency WHERE Code = 'JPY'"
../lab-sql.sh postgres learn "SELECT code, currency_name FROM public.isocurrency WHERE code = 'JPY'"
../lab-sql.sh mysql learn "SELECT Code, CurrencyName FROM IsoCurrency WHERE Code = 'JPY'"
../lab-sql.sh mariadb learn "SELECT Code, CurrencyName FROM IsoCurrency WHERE Code = 'JPY'"
```

Still five rows: the `JPY` row was **updated** (matched on `Code`), not duplicated. The other four
no-op. That's `MergeType: "Insert/Update"`. (Set it to `Insert` and the update would be skipped; set
it to `Insert/Update/Delete` and rows you remove from the file would be deleted from the target.)

## Step 5: Cast the data with DataTongs

You won't hand-type content files for real tables — **DataTongs** casts them out of a source, the way
SchemaTongs casts schema:

```bash
# from level2-module-05/<engine>
datatongs --ConfigFile:tongs.settings.json
```

SQL Server:

```
Casting data for: dbo.IsoCurrency
  Extracted 5 row(s) from dbo.IsoCurrency.
  Writing contents to : .\cast\dbo.IsoCurrency.tabledata
  Writing merge script to : .\cast\Populate dbo.IsoCurrency.sql
```

PostgreSQL:

```
Casting data for: public.isocurrency
  Extracted 5 row(s) from public.isocurrency.
  Writing contents to : .\cast\public.isocurrency.tabledata
  Writing merge script to : .\cast\Populate public.isocurrency.sql
```

MySQL and MariaDB:

```
Casting data for: IsoCurrency
  Extracted 5 row(s) from IsoCurrency.
  Writing contents to : .\cast\IsoCurrency.tabledata
  Writing merge script to : .\cast\Populate IsoCurrency.sql
```

That's Windows; on Linux and macOS the paths read `./cast/`.

Look in the generated `cast/` folder. Two artifacts, and the difference matters (SQL Server names
shown):

- **`dbo.IsoCurrency.tabledata`** — the rows. This is what you drop into a package's `data/` folder
  for `DataDelivery` to ship; SchemaQuench builds its own merge from it at deploy time.
- **`Populate dbo.IsoCurrency.sql`** — a standalone MERGE script. Data delivery does **not** use this;
  it's for running the merge by hand, handing to a DBA, dropping into a script folder as an override,
  or using the data outside SchemaQuench entirely. It's standalone because `tongs.settings.json` sets
  `"ShouldCast": { "TokenizeScripts": false }`, which writes the rows into the script itself. Leave that
  out (the default) and the script reads its rows through a `{{dbo.IsoCurrency.tabledata}}` token that
  SchemaQuench fills in only inside a package; cast to a folder outside one, DataTongs warns that it
  can't wire the token and exits `1`.

**Open that script before you hand it to anybody.** You are about to give someone a statement that writes
to their table, and the shape of it is the whole question:

```bash
# from level2-module-05/<engine>
cat cast/Populate*.sql
```

On SQL Server it reads (trimmed):

```sql
MERGE INTO [dbo].[IsoCurrency] AS Target
USING ( SELECT [Code],[CurrencyName],[IsoNumber] FROM OPENJSON(@v_json) WITH (...) ) AS Source
ON Source.[Code] = Target.[Code]
WHEN MATCHED AND (...) THEN
  UPDATE SET ...
WHEN NOT MATCHED BY TARGET THEN
  INSERT (...) VALUES (...)
;
```

Two branches: update what matches, insert what is missing. **Nothing deletes.** Rows in the target that
the content file does not mention are left exactly where they are.

That is the default, and it is opt-in for a reason. Add `"MergeDelete": true` to `ShouldCast` and a third
branch appears:

```sql
WHEN NOT MATCHED BY SOURCE THEN
  DELETE
```

Now the script is a **full sync**: anything in the table that is not in your content file is removed. That
is a legitimate thing to want — it is what `MergeType: "Insert/Update/Delete"` asks for on a declared
`DataDelivery` — but it is a very different script to hand a DBA, and the only visible difference is those
two lines. Read the branches before you run it, every time.

(`cast/` is generated output — leave it out of source control.)

### An exit code a pipeline can trust

A cast in CI has to fail when it didn't get everything you asked for. Ask for one more table — one that isn't
there — by adding a second entry to `Tables` for this run only:

```bash
# from level2-module-05/<engine>
SmithySettings_Tables__1__Name=NoSuchTable SmithySettings_Tables__1__KeyColumns=Id datatongs --ConfigFile:tongs.settings.json
echo "exit $?"
```

```
  Casting data for: NoSuchTable
ERROR:   Table dbo.NoSuchTable does not exist in source database. Skipping table.
=== DataTongs Summary ===
  Tables processed: 1
  Skipped: 1
Exit code 1: the run did not produce everything asked of it (1 table(s) skipped); each is logged above.
DataTongs completed.
exit 1
```

(SQL Server shown; the other engines name the table in their own form.) `IsoCurrency` was cast as before,
`NoSuchTable` was skipped, and the run exits `1`: it finished, but without everything you asked for. A table
that fails partway through its extraction exits `2`. Only a run that produced every table exits `0`, so
`datatongs … || exit 1` in a pipeline means what it says. Read the exit code, not the last line — `DataTongs
completed.` prints either way.

(Before 2.7.2, DataTongs exited `0` however many tables it skipped or failed — so on 2.7.0 or 2.7.1 this run
exits `0`.)

## Step 6: Let DataTongs write the delivery block

Step 1's `DataDelivery` block was written by hand. For a real table you'd rather not: DataTongs can cast the rows
straight into the package **and** write the block. Take the block out of your engine's `IsoCurrency` table file
(delete the whole `"DataDelivery": { … }` entry):

<!-- walk: python -I "$WALK_TOOLS/jedit.py" "<engine>/Package/Templates/Main/Tables/*.json" del DataDelivery -->
```bash
# from level2-module-05/<engine>
grep -c DataDelivery Package/Templates/Main/Tables/*.json
# → 0
```

Now cast with `--ConfigureDataDelivery`, writing the content file into the package's `data/` folder:

```bash
# from level2-module-05/<engine>
datatongs --ConfigFile:tongs.settings.json --ConfigureDataDelivery --ContentPath:./Package/Templates/Main/data
```

SQL Server:

```
  ConfigureDataDelivery is enabled; merge scripts will be suppressed for tables where data delivery is configured (OutputScripts defaulted).
  ...
  Casting data for: dbo.IsoCurrency
    Extracted 5 row(s) from dbo.IsoCurrency.
    Writing contents to : ./Package/Templates/Main/data\dbo.IsoCurrency.tabledata
    Updated data delivery config for IsoCurrency
```

DataTongs walked up from `ContentPath` to the folder holding `Template.json`, found the table's file in
`Tables/`, and wrote the block back:

```bash
# from level2-module-05/<engine>
grep -A4 '"DataDelivery"' Package/Templates/Main/Tables/*.json
```

```json
"DataDelivery": {
  "ContentFile": "data/dbo.IsoCurrency.tabledata",
  "MergeType": "Insert/Update",
  "MatchColumns": "Code"
}
```

The same block you started with. `ContentFile` is the path it just wrote, relative to the template. `MatchColumns`
is the `KeyColumns` from `tongs.settings.json`. `MergeType` is `Insert/Update` because nothing in `ShouldCast` asked
for deletes; add `"MergeDelete": true` and it would be `Insert/Update/Delete`, or set `MergeType` on the table's
entry in `Tables` to choose it outright. PostgreSQL also writes `"MergeUpdateDescendents": true`, and MySQL and
MariaDB write `"TimeZone": "+00:00"`, so a `TIMESTAMP` reads back in the zone it was cast in.

No `Populate` script this time: once a table's delivery is configured, a merge script carrying the same rows would
deliver them twice, so DataTongs writes only the content file. Deploy: the delivery runs as it did in Step 3, and
the MERGE finds every row already matching, because the content file was cast from this table:

```bash
# from level2-module-05/<engine>
schemaquench --ConfigFile:deploy.settings.json
```

```bash
# from level2-module-05
../lab-sql.sh sqlserver learn "SELECT COUNT(*) FROM dbo.IsoCurrency"
../lab-sql.sh postgres learn "SELECT count(*) FROM public.isocurrency"
../lab-sql.sh mysql learn "SELECT COUNT(*) FROM IsoCurrency"
../lab-sql.sh mariadb learn "SELECT COUNT(*) FROM IsoCurrency"
# → 5
```

That's the loop for every lookup table you bring under the package: list it in `Tables` with its key, cast with
`--ConfigureDataDelivery`, commit what changed.

## Per-engine notes

| | SQL Server | PostgreSQL | MySQL |
| --- | --- | --- | --- |
| New-table wording | `Adding new table [dbo].[IsoCurrency]` | `Create new table public.isocurrency` | ``Create table `IsoCurrency` `` |
| Merge idiom | `MERGE` + `OPENJSON` | `MERGE` + `JSON_ARRAY_ELEMENTS` over `json` | `INSERT … ON DUPLICATE KEY UPDATE` (+ `DELETE` for full sync) |
| Content file | `data/dbo.IsoCurrency.tabledata` | `data/public.isocurrency.tabledata` | `data/IsoCurrency.tabledata` |
| Identifier case | bracketed, mixed-case | folded to lowercase | backticked |

> *MariaDB is a fourth platform in the MySQL family — its own `Platform: MariaDb` selection and native package, not the MySQL package retargeted. Its dialect matches MySQL except for a few DDL specifics (invisible indexes, check-constraint drops, column-default reporting) that SchemaSmith handles for you.*

`MergeType`, `MatchColumns`, and the `.tabledata` shape are identical across engines — SchemaSmith
emits the right merge per engine. PostgreSQL (15+) and SQL Server have native `MERGE`; MySQL uses
`INSERT … ON DUPLICATE KEY UPDATE` plus a companion `DELETE` for full sync.

## The principle

Reference data belongs with the schema it serves — versioned in the same package, deployed by the
same run. A `DataDelivery` block points a table at a `.tabledata` content file; SchemaQuench MERGEs it
in idempotently, with the `MergeType` you choose. DataTongs casts those content files out of a live
source so you never hand-type them. Schema and data, cast from one source of truth and hardened
together — no post-deploy `INSERT` scripts, no drift between the structure and the rows it needs.
