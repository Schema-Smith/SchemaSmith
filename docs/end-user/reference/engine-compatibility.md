# Engine Version Compatibility

Each schema package targets a single engine, declared by `Platform` in its `Product.json`, and SchemaQuench adapts the DDL it generates to the version of that engine on each target rather than demanding uniformity. The minimum supported version for every engine is listed in the table below. When you need to enforce a version floor, declare it once in `Product.json`.

## Supported engine range

These are the minimum versions SchemaSmith supports for deployment:

| Platform | Minimum supported |
|----------|------------------|
| SQL Server | 2008 (major version 10) |
| PostgreSQL | 12 |
| MySQL | 5.7.16 on the 5.7 line; 8.0.11 on the 8.0 line |
| MariaDB | 10.2.13 |

**MySQL's floor is a patch, on two lines:** each line's oldest GA that can still be run. That is 5.7.16 on the 5.7 line (older 5.7 images no longer load) and 8.0.11 on the 8.0 line (its first GA). 5.7.0-5.7.15 and 8.0.0-8.0.10 are refused before anything runs, naming the detected version. Within the 8.0 line, features that arrived in a later patch (functional indexes and expression defaults in 8.0.13, enforced CHECK constraints in 8.0.16, multi-valued indexes in 8.0.17, invisible columns in 8.0.23) are each gated on their own patch and degrade through the unsupported-feature policy below it. On 8.0.11, 8.0.12 and 8.0.16 table data delivery shreds rows without `JSON_TABLE`, which 8.0.11 and 8.0.12 refuse to an account without `SELECT` on every database and 8.0.16 crashes on inside a deleting merge; the engine fixed both (in 8.0.13 and 8.0.17), and large deliveries there are slower (20,000 rows took 32 seconds on 8.0.12 against 4.5 on 8.0.13). A hand-written script that calls `JSON_TABLE` needs `SELECT ON *.*` on 8.0.11 and 8.0.12. MariaDB's floor is a patch too: 10.2.13. The `JSON` type SchemaSmith's helpers declare arrived in 10.2.7, but 10.2.7 and 10.2.8 return NULL from every JSON function that builds a string holding a backtick, and every extracted name holds one; table data delivery arrives altered on 10.2.9 and 10.2.10, and runs the server out of memory on 10.2.11 and 10.2.12.

**And the other end of the range is measured, not assumed.** Every CI leg names a fixed version, never
`latest`: each engine's newest release has a leg of its own, alongside the floor and the versions in
between. On a merge that is SQL Server 2017, 2019, 2022 and 2025; PostgreSQL 12 through 18; MySQL 5.7.16,
5.7, 8.0.11, 8.0, 8.4, 9.7 and 26; and MariaDB 10.2, 10.6, 11.4, 11.8, 12.3 and 13. A separate check, the
Engine Ceiling Ratchet, asks each engine's newest published image which version it is and **fails** when
no pinned leg covers it. A leg that floated would rotate coverage instead of accumulating it: the version
it used to test would stop being tested the moment it moved. Clearing that failure is a decision (add a
leg for the new version, or knowingly accept the hole), which is what keeps "through current" from
decaying into "current as of whenever someone last looked".

**SQL Server 2008 to 2016.** Microsoft publishes no Linux container image for SQL Server 2008 R2, 2012,
2014 or 2016, so CI cannot start them. They are tested as real installations before every release, and
each result is recorded against the commit it ran on. [How We Test](how-we-test.md) lists every leg, in
CI and out of it.

> **What "verified against current" does and does not promise.** It means the full suite runs green on
> that engine — SchemaSmith's SQL parses, deploys and compares correctly there. It does **not** mean every
> feature a newer version introduced is modelled: a data type or DDL form SchemaSmith does not know about
> is carried through as an opaque type string or simply not offered, rather than supported natively. If
> you depend on something a recent release added, check the [Engine Version
> Compatibility](#engine-version-compatibility) matrix below for whether it is declared.

**These floors are enforced automatically — you don't declare anything.** Before any deployment (SchemaQuench) or extraction (SchemaTongs) work begins, the target server's version is detected and logged; a below-floor server aborts the run with a clear "unsupported version" message instead of failing later with a raw engine error. For SQL Server, the target database's `compatibility_level` is checked too — it must be `100` or higher (SQL Server 2008); a database below that is reported distinctly from a too-old server. Between compatibility levels 100 and 120 SchemaSmith ingests its schema model as XML rather than JSON (`OPENJSON`'s JSON path is a parse error below 130) — automatically, see [Version-adaptive code generation](#version-adaptive-code-generation) below. `MinimumVersion` (below) is a separate, opt-in gate for raising the floor *further* per product.

**MySQL 5.7 / MariaDB 10.2 — what adapts at the floor.** The schema model parses on both (a version-agnostic `JSON_EXTRACT` shred replaces `JSON_TABLE`, which is MySQL 8.0 / MariaDB 10.6), and column/index renames that need newer DDL fall back to an equivalent path automatically (a below-`RENAME COLUMN`/`RENAME INDEX` target gets `CHANGE COLUMN` / drop-and-recreate — same end state). A few features have no equivalent below their introduction and degrade through the unsupported-feature policy (`Target:UnsupportedFeaturePolicy`, default `warn` → apply without the feature + a downgrade-manifest line; `fail` → abort): **CHECK constraints** require MySQL **8.0.16** or MariaDB **10.2.22**; **descending index key parts** are stored ascending below MySQL 8.0 / MariaDB 10.8; and **automatic table-data delivery** requires MySQL **8.0** (on MariaDB 10.2 it works via a recursive-CTE shred — full support; below the MySQL floor, use manual data scripts). **The hard wall is the floor itself, and it is not really about JSON.** MySQL **5.6** and MariaDB **10.1** are rejected outright because they have no way to expand a payload into ROWS: no JSON functions (MySQL 5.7 / MariaDB 10.2), no recursive CTE (MySQL 8.0 / MariaDB 10.2), and no set-returning XML shredder at any version. They do have XML — `ExtractValue()` and `UpdateXML()` — but those are *scalar*: one XPath, one string. That is the difference from SQL Server, where the fallback below the JSON cliff works because the `xml` type carries `.nodes()`, which returns a rowset. There is no MySQL-family equivalent to fall back to, which is also why MariaDB 10.2 is the first version that can deliver data at all — it is where recursive CTEs arrive.

## MinimumVersion pre-flight gate

You can raise the floor for a specific product by declaring `MinimumVersion` in `Product.json`. Before any deployment work begins, SchemaQuench detects the version of every resolved target. If any target is below the declared floor, the entire run aborts with a manifest naming each below-floor server and its detected version. Nothing is deployed -- no partial work, no side effects on any target.

See [Schema Packages -- Product.json](schema-packages.md#productjson) for the accepted value formats (`16` or `2022` for SQL Server; `15` for PostgreSQL; `8.0` for MySQL; `10.6` for MariaDB) and configuration details. The declared value may be any supported version — for example `5.7.16` (MySQL) or `10.2.13` (MariaDB) to pin exactly at the floor. On MySQL and MariaDB a value with a patch is compared patch for patch, so `8.0.30` refuses an 8.0.22 server; a value with a pre-release suffix, such as PostgreSQL `18beta1`, reads as its leading number.

If a target's version cannot be determined, that is a hard error -- SchemaQuench never deploys blind against an unknown version. An unparseable `MinimumVersion` value fails at startup before any connections open.

**On SQL Server it is the server's version, not the database's compatibility level.** A database at level `100` on a SQL Server 2022 server passes a `MinimumVersion` of `2016`, and the features SchemaSmith gates on the server's version (dynamic data masking, for one) deploy there. To require a compatibility level, check it in the template's `BaselineValidationScript`, which stops that database's deployment before any change -- for example `SELECT CAST(CASE WHEN compatibility_level >= 130 THEN 1 ELSE 0 END AS BIT) FROM sys.databases WHERE name = DB_NAME()` -- or gate a folder or object on `{{CompatibilityLevel}}` (see [Gating on the target version](schemaquench.md#gating-on-the-target-version)).

### The detected version is reported in each engine's own form

Pre-flight logs the version it detected for every server, and -- **with one exception** -- that string is whatever the engine itself publishes; SchemaSmith does not reshape the four into a common format. They look quite different, and that is deliberate rather than an inconsistency to work around:

| Platform | Detected version reads like | Why that precision |
|----------|-----------------------------|--------------------|
| SQL Server | `16.0.4260.1` (full build) | Servicing level is load-bearing: `CREATE OR ALTER` arrived in 2016 **SP1**, so `13.0.4001` and `13.0.1601` are the same major and behave differently. |
| PostgreSQL | `16` (major) | PostgreSQL gates features on the major; the minor carries no capability difference to report. The server reports `server_version_num` as a packed integer (`160013`); SchemaSmith normalizes it to the major for display. It is the one engine whose logged version is not the raw string the server published. |
| MySQL | `8.0.45` | Feature boundaries land mid-major -- CHECK constraints at **8.0.16**, so a major alone cannot answer the question. |
| MariaDB | `11.4.12-MariaDB-ubu2404` | Same reason, plus the vendor/build tail the server appends -- `RENAME COLUMN` at **10.5.2**, native `UUID` at **10.7**. |

Normalizing all four to a bare major would read tidier and tell you less: on three of the four engines it would discard the digits SchemaSmith's own version gates turn on, and a degrade you needed to diagnose would become invisible in the log. **The comparison is unaffected either way** -- the floor check and `MinimumVersion` both parse each engine's form correctly, so a passing or failing verdict never depends on how the string is printed.

What you *declare* is a separate, friendlier grammar: `MinimumVersion` takes `16` or `2022` on SQL Server, `15` on PostgreSQL, `8.0` or `8.0.30` on MySQL, `10.6` or `10.6.4` on MariaDB. You never have to match the detected string's shape -- declare the floor you need and SchemaSmith compares it correctly against whatever the server reports.

## Version-adaptive code generation

When the supported range across your targets diverges, SchemaSmith adapts the DDL it generates automatically. There is nothing to configure -- you deploy the same package to older and newer engine versions and SchemaSmith picks the right form for each target.

### PostgreSQL

The following cases apply only to PostgreSQL, whose supported range (12 through current) spans versions that differ in available DDL.

A feature a target version lacks is either taken by an equivalent longer path (same end state), or -- where there is no equivalent -- degraded through the **unsupported-feature policy** (`Target:UnsupportedFeaturePolicy`, default `warn`): the object is emitted without the unsupported aspect and each affected object is listed under **Unsupported Feature Downgrades** in the deployment summary, so you know exactly what was relaxed. Set `Target:UnsupportedFeaturePolicy=fail` (for example `SmithySettings_Target__UnsupportedFeaturePolicy=fail`) to abort instead with a "requires PostgreSQL N" message rather than deploy a silently-degraded schema.

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **`NULLS NOT DISTINCT`** (unique index / constraint) | PostgreSQL 15 | emits the object *without* the clause + records a downgrade |
| **Unlogged sequence** (`"PersistenceType": "Unlogged"`) | PostgreSQL 15 | creates the sequence logged and leaves an existing one's persistence alone + records a downgrade |
| **`MERGE` data delivery** (`Insert/Update`) | PostgreSQL 15 | uses a manual, NULL-safe INSERT + UPDATE upsert with identical semantics |
| **In-place generated-column expression change** (`SET EXPRESSION`) | PostgreSQL 17 | drops and re-adds the generated column (data type, collation, nullability, storage, compression preserved) |
| **Per-column compression** (`SET COMPRESSION`) | PostgreSQL 14 | omits the compression + records a downgrade |
| **Statistics target** (`StatisticsTarget` on an extended-statistics object) | PostgreSQL 13 | creates the object without a target + records a downgrade |
| **Expression statistics** (`CREATE STATISTICS` on an expression) | PostgreSQL 14 | skips the statistic + records a downgrade |
| **Removing a column's generation** (`DROP EXPRESSION`) | PostgreSQL 13 | drops and re-adds the column as a plain column + records a downgrade (the previously-computed values are not preserved, unlike the in-place conversion available on 13+). Under `fail` the deploy is refused before anything is dropped |
| **Table access method** (changing it on an existing table, `SET ACCESS METHOD`) | PostgreSQL 15 | leaves the table on its current access method + records a downgrade. A new table gets its declared method on every supported version (`CREATE TABLE ... USING`, PostgreSQL 12) |
| **Table access method on a partitioned table** (`AccessMethod` with `Partitioning`) | PostgreSQL 17 | creates the partitioned table without one, so its partitions take the database's default + records a downgrade |
| **`VIRTUAL` generated columns** | PostgreSQL 18 | skips the column + records a downgrade (`STORED` is unaffected — it has been available since 12) |
| **`NOT ENFORCED` constraints** (a check constraint or foreign key with `Enforced: false`) | PostgreSQL 18 | creates the constraint enforced + records a downgrade; `Validated: false` (`NOT VALID`) is available since 12 |
| **`WITHOUT OVERLAPS`** (a primary key or unique constraint with `WithoutOverlaps: true`, a temporal key) | PostgreSQL 18 | creates the key without the clause + records a downgrade; on 18 the key needs the `btree_gist` extension when a key column is scalar |
| **Online foreign key on a partitioned table** (`OnlineApply` `Prefer`) | PostgreSQL 18 | adds the key with the plain statement, which checks the rows while it holds its locks, and records `unavailable` as its mode; under `Require` the deploy is refused, naming the key |
| **`ON DELETE SET NULL (columns)`** (a foreign key with `SetNullColumns`, also `SET DEFAULT`) | PostgreSQL 15 | creates the key with the plain action, which sets every key column + records a downgrade |

The version-sensitive system-catalog reads SchemaSmith uses to compare and extract state (per-column compression, expression statistics, `NULLS NOT DISTINCT`, INCLUDE columns) are branched automatically so they parse on the older server too — extraction and idempotency work the same on 12 as on current PostgreSQL. Delete-on-absence data delivery uses a single `MERGE … WHEN NOT MATCHED BY SOURCE THEN DELETE` on 17+ and a `MERGE` + follow-on `DELETE … WHERE NOT EXISTS` (keyed identically, same merge filter) on 15/16; below 15 it is the same version-agnostic `DELETE`. In every case the end state is identical — deploy the same package to PostgreSQL 12 through current and you get the same database, minus only the features the target genuinely cannot support (which the deployment summary names).

### SQL Server

Two independent adaptations, both automatic. Below **compatibility level** 130 (SQL Server 2016) SchemaSmith switches its entire model-ingest and compare encoding from JSON to XML. Separately, features introduced after the target's **server version** are degraded through the unsupported-feature policy, exactly as on the other engines.

**Adaptation 1 — the encoding switch (compatibility-level gated).** This one is not a degrade; nothing is lost. SchemaSmith hands its parsed schema model to the server as JSON (`OPENJSON` / `FOR JSON`) at compatibility level 130 and above, and as XML (`.nodes()` / `.value()` / `FOR XML PATH`) below 130 — because `OPENJSON`'s JSON path is a parse error under compatibility level 130. The switch is chosen from the detected compatibility level and server version, and applies to deployment (SchemaQuench) and extraction (SchemaTongs) alike, reaching down to compatibility level 100 (SQL Server 2008). Constructs SchemaSmith itself uses — `STRING_AGG … WITHIN GROUP` and `STRING_SPLIT` — fall back to `FOR XML PATH` ordered aggregation and a split function on the XML path, so the end state is identical to a modern deployment. **These two are gated differently, and only one gate is the compatibility level.** `STRING_SPLIT` requires compatibility level 130. `STRING_AGG` requires **SQL Server 2017** (server major 14) and is not compatibility-level gated at all — it parses at every level down to 100 on a server that has it. The distinction matters because a SQL Server 2016 server reports compatibility level 130 while having no `STRING_AGG` whatsoever, so the fallback is chosen from the detected server version, not the compatibility level alone. (`STRING_AGG`'s optional `WITHIN GROUP (ORDER BY …)` clause additionally requires compatibility level 110.)

#### Forcing the encoding

`auto` is the default and picks correctly from the detected compatibility level and server version. The override is a diagnostic escape hatch, not a tuning knob: **there is no schema you can express on one encoding and not the other, and no performance or feature difference to buy.** The resulting database is identical either way.

| Setting | Read by | Values |
|---|---|---|
| `Target:CompatEncoding` | SchemaQuench (deployment) | `auto` (default), `legacy` (XML), `modern` (JSON) |
| `Source:CompatEncoding` | SchemaTongs (extraction) | same three |

For example `SmithySettings_Target__CompatEncoding=legacy`. DataTongs honours `Source:CompatEncoding` too, for the queries it builds a delivery script from. Any other value forces nothing: the encoding is chosen as for `auto`, and SchemaQuench warns that the value is ignored.

> **Don't confuse this with `DeliveryEncoding`.** Two settings, both with "encoding" in the name, and they control unrelated things. **`CompatEncoding`** (this one) is how SchemaSmith talks to SQL Server about *its own schema model* — invisible in your package and in the resulting database. **[`ShouldCast:DeliveryEncoding`](datatongs.md#delivery-encoding-xml-for-legacy-sql-server)** is a DataTongs feature that decides the format of the *data content files it writes* — `Json` or `Xml` — which is what you want when porting data to another platform or handing it to an external vendor. Changing one tells you nothing about the other.

**What it actually changes.** The encoding is how SchemaSmith hands its own parsed model to SQL Server and reads it back — internal plumbing between the tool and the server, not anything about your package, your DDL, or the database that results. Concretely it selects which helper procedures are installed: on `legacy`, five are replaced by XML twins (`BootstrapTableQuench`, `IndexOnlyQuench`, `IndexedViewQuench`, `GenerateTableJson`, `GenerateIndexedViewJson`) and the JSON-only `fn_FormatJson` is not installed at all. The setting is part of the kindle stamp, so changing it re-installs the matching helper set on the next run.

**Where you'd see it.** SchemaQuench logs the encoding it resolved for each database during pre-flight; SchemaTongs names it per object as it extracts — `Cast Json for dbo.Customer` / `Cast Xml for dbo.Customer`.

**When it is genuinely useful.** Reproducing a legacy-path problem on hardware you actually have: set `legacy` against a modern server and SchemaSmith takes exactly the code path a SQL Server 2008–2016 target would, with no old server to maintain. That is the case it exists for.

> **`modern` cannot rescue an old target.** Forcing JSON onto a database below compatibility level 130, or a server below 2017, enables nothing — `OPENJSON`'s JSON path is a parse error there and `STRING_AGG` does not exist, so the run fails during kindling rather than degrading. `auto` already chooses JSON wherever JSON works, so there is no target where `modern` succeeds and `auto` would not have picked it anyway.

**What `legacy` costs you.** One thing, and only on extraction: the open-ended custom-property `Extensions` bag is dropped when SchemaTongs reverse-engineers a table on the XML encoding (the callout below). The typed model — columns, indexes, keys, constraints, statistics — round-trips intact.

> **Legacy fallback (SQL Server only):** On the XML (legacy) encoding, the open-ended custom-property `Extensions` bag is dropped when SchemaTongs reverse-engineers a table below the JSON cliff. The typed schema model — columns, indexes, keys, constraints, statistics — round-trips intact; only the free-form `Extensions` metadata is not carried on the legacy encoding.

**Adaptation 2 — feature degrades (server-version gated).** The same **unsupported-feature policy** the other engines use (`Target:UnsupportedFeaturePolicy`, default `warn`): a feature the target's server version predates is applied without the unsupported aspect and each affected object is listed under **Unsupported Feature Downgrades** in the deployment summary. Set `Target:UnsupportedFeaturePolicy=fail` to abort instead, naming the required version. These gate on the **server version**, not the compatibility level — a modern server hosting a database left at an old compatibility level still supports all of them.

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **Temporal tables** (`IsTemporal`, `SYSTEM_VERSIONING`) | SQL Server 2016 | creates the table *without* system-versioning + records a downgrade |
| **Dynamic data masking** (`MASKED WITH`) | SQL Server 2016 | creates the column *unmasked* + records a downgrade |
| **Always Encrypted** (`ENCRYPTED WITH`) | SQL Server 2016 | creates the column *unencrypted* + records a downgrade |
| **Nonclustered columnstore index** | SQL Server 2012 | skips the index + records a downgrade |
| **Declared SQL Server sequence** (`Sequences/*.json`) | SQL Server 2012 | skips the sequence + records a downgrade |
| **Clustered columnstore index** | SQL Server 2014 | skips the index + records a downgrade |
| **Writable nonclustered columnstore** | SQL Server 2016 | skips the index + records a downgrade. On 2012 and 2014 a nonclustered columnstore index makes its table read-only, so creating it would change what the application can do. An index already on the table is left in place |
| **Clustered columnstore beside rowstore indexes** | SQL Server 2016 | skips the columnstore index and keeps the rowstore indexes, which carry keys and uniqueness + records a downgrade. SQL Server 2014 refuses the combination. An index already on the table is left in place |
| **Clustered columnstore over a `(max)` or computed column** (a new clustered columnstore index on a table with a `(max)` or non-persisted computed column) | SQL Server 2017 | skips the index + records a downgrade; the engine refuses it below 2017 |
| **Ordered clustered columnstore** (`Order` on a clustered columnstore index) | SQL Server 2022 | creates the index unordered + records a downgrade |
| **Ordered nonclustered columnstore** (`Order` on a nonclustered columnstore index) | SQL Server 2025 | creates the index unordered + records a downgrade |
| **Spatial index AUTO_GRID tessellation** (`GEOMETRY_AUTO_GRID`, `GEOGRAPHY_AUTO_GRID`) | SQL Server 2012 | creates the index with the `GRID` scheme of the same family, and that scheme's defaults for anything not declared + records a downgrade. A redeploy leaves it as it is |
| **Spatial index compression** (`SpatialIndexes` `CompressionType` `ROW` or `PAGE`) | SQL Server 2012 | creates the index uncompressed + records a downgrade; 2008 R2 has no `DATA_COMPRESSION` on a spatial index on any edition. A redeploy leaves it as it is |
| **Memory-optimized constraints** (a foreign key, `CHECK`, `UNIQUE` index or constraint, or `(max)` column on a `MemoryOptimized` table) | SQL Server 2016 | refuses the deploy before any change, naming each table and what it declares: 2014's In-Memory OLTP has none of them and cannot alter the table to add them later. (2014 hosts memory-optimized tables only on Enterprise, Developer and Evaluation editions.) |
| **Memory-optimized computed columns** | SQL Server 2017 | refuses the deploy before any change, naming each table, for the same reason |
| **Online index build** (`OnlineApply` `Prefer`) | SQL Server 2012, Enterprise, Developer or Evaluation edition, Azure SQL Database or Managed Instance | builds the index with the plain statement and records `unavailable` as its mode; Standard, Web and Express have no online build at any version. Under `Require` the deploy is refused, naming the index |
| **Online column change** (`OnlineApply` `Prefer`) | SQL Server 2016, Enterprise, Developer or Evaluation edition, Azure SQL Database or Managed Instance | changes the column with the plain `ALTER COLUMN` and records `unavailable` as its mode. Under `Require` the deploy is refused, naming the column |
| **Resumable index build** (`OnlineApplyMaxDuration`) | SQL Server 2019 | builds the index online without `RESUMABLE` |
| **Selective XML index** (`Selective`, `ForPath`) | SQL Server 2012 SP1 | skips the selective XML index and every secondary on it, so the table deploys without them + records a downgrade. On SQL Server 2012 the feature is also off in each database until `sys.sp_db_selective_xml_index` turns it on, and it is skipped the same way until then |
| **JSON index** (`JsonIndexes`) | SQL Server 2025 | skips the JSON index, so the table deploys without it + records a downgrade. A JSON index needs a `json` column, which is 2025 too, so this is reached only by a package that declares one on another type |
| **Graph tables** (`NODE` / `EDGE`) | SQL Server 2017 | creates the table with all its declared columns, *without* graph semantics + records a downgrade |
| **Edge constraints** (`EdgeConstraints` on an edge table) | SQL Server 2019 | creates the edge table without the constraint + records a downgrade |
| **Ledger tables** | SQL Server 2022 | creates an ordinary table + records a downgrade. The direction is deliberate: a ledger table cannot be converted or dropped afterwards, so not creating one is far easier to recover from than creating one by accident |
| **Database-scoped configuration setting** (`ScopedConfiguration` in `DatabaseSettings.json`) | SQL Server 2016 | reads nothing and reports the setting as one that cannot be fixed on this server, at its `OnDrift` level |
| **XML compression** | SQL Server 2022 | creates the table, index or XML index without the compression clause + records a downgrade. Nothing an application can observe changes — only the storage saving is lost |

> **Check the manifest before deploying to a pre-2016 target.** Under the default `warn`, a masked column is created unmasked and an Always Encrypted column is created unencrypted — the deploy completes and the downgrade is recorded (the run exits `1`, outcome `Incomplete`), but the protection is not there. If a silently-unprotected column is worse for you than a failed deployment, set `Target:UnsupportedFeaturePolicy=fail`.

One further case is compatibility-level gated rather than version gated: a `Json`-encoded [data delivery](table-json.md#content-encoding) aimed at a below-130 SQL Server target is not degraded at all. SchemaQuench converts the content to the XML shape as it reads it and delivers it through the XML merge, which works at every compatibility level, so nothing is skipped and the package needs no change.

**Two are gated on the server's *edition*.** Before SQL Server 2016 SP1, **Data compression** (`CompressionType` `ROW` or `PAGE`) and **columnstore indexes** need Enterprise or Developer edition; Standard, Web and Express refuse them. There, the table or index is created uncompressed and a columnstore index is skipped, each with a downgrade recorded. From 2016 SP1 every edition has both.

**Full-text statistical semantics** (`STATISTICAL_SEMANTICS` on a full-text column) needs a semantic language statistics database registered on the server; without one, SQL Server refuses the whole full-text index. The index is created without semantic statistics and a downgrade is recorded.

**Full-text indexes without Full-Text Search** fail on a server that has no Full-Text Search installed, which includes the stock SQL Server Linux container images until the `mssql-server-fts` package is added. The table deploys without its full-text index and a downgrade is recorded; under `fail` the deploy is refused before any change, naming each table. A later deploy to a server that has it creates the index.

**Three more route through the same policy but are gated on server *state*, not version** — every supported version can do them, if the feature is turned on. **Change Data Capture** and **Change Tracking** need the feature enabled on the database; **FILESTREAM** columns need FILESTREAM enabled on the server *and* a FILESTREAM filegroup on the database. Where the prerequisite is absent, the object is deployed without that aspect and a downgrade is recorded, exactly as a version degrade would be — so a package that assumes CDC is on does not fail, it quietly deploys without it under the default `warn`. Enable the prerequisite, or set `Target:UnsupportedFeaturePolicy=fail`, if that is not what you want.

### MySQL / MariaDB

The supported range (MySQL 5.7.16 and 8.0.11 through current, MariaDB 10.2.13 through current) spans versions that differ in available DDL and JSON support, so the same package adapts per target.

The schema model itself parses on every supported version — a version-agnostic `JSON_EXTRACT` shred stands in for `JSON_TABLE` (MySQL 8.0 / MariaDB 10.6), so nothing about kindling or ingest depends on the target version. Beyond that, a feature a target lacks is either taken by an equivalent path (same end state) or degraded through the **unsupported-feature policy** (`Target:UnsupportedFeaturePolicy`, default `warn` → emit without the feature + an **Unsupported Feature Downgrades** line; `fail` → abort with a "requires MySQL N" message):

| Authored feature | Requires | Below that version, SchemaSmith… |
|---|---|---|
| **Column rename** (`RENAME COLUMN`) | MySQL 8.0 / MariaDB 10.5.2 | reproduces the rename with `CHANGE COLUMN`, reconstructing the current column definition (same end state) |
| **Index rename** (`RENAME INDEX`) | MariaDB 10.5.2 (MySQL 5.7 has it) | drops and recreates the index under the new name from its live definition (same end state) |
| **Instant column add or drop** (`OnlineApply` `Prefer` or `Require`) | MySQL 8.0.29 / MariaDB 10.4 | adds or drops the column with `ALGORITHM=INPLACE, LOCK=NONE` instead, which rebuilds the table without blocking writes, and records `online` as its mode. MySQL 8.0.12–8.0.28 and MariaDB 10.3 add instantly only at the end of the table; MySQL 5.7 and MariaDB 10.2 have no `INSTANT` |
| **Online table copy** (`OnlineApply` `Prefer`, `ALGORITHM=COPY, LOCK=NONE`) | MariaDB 11.2 (MySQL: no equivalent at any version) | a change `INPLACE` cannot take, such as a column type change, runs as written, blocking writes while it copies, and records `unavailable` as its mode; under `Require` the deploy is refused, naming the statement |
| **CHECK constraints** | MySQL 8.0.16 / MariaDB 10.2.22 | emits the table *without* the check + records a downgrade (MySQL before 8.0.16 parses and ignores CHECK, so it can neither be created nor detected; MariaDB before 10.2.22 has no `INFORMATION_SCHEMA.CHECK_CONSTRAINTS`, so a deployed check cannot be read back). On MariaDB a column's own `CheckExpression` is skipped and recorded the same way. A check's `Enforced: false` (`NOT ENFORCED`, MySQL only) rides the same gate. Because a check cannot be read on MariaDB before 10.2.22, one created outside SchemaSmith is not dropped ahead of a column it reads, so removing that column fails with the engine's error; drop the check in a `Before` script |
| **Invisible index** (`INVISIBLE`; MariaDB `IGNORED`) | MySQL 8.0 / MariaDB 10.6 | stores the index *visible* — the visibility clause is suppressed — + records a downgrade. The modified-index compare ignores the visibility difference below the floor, so re-deploys stay idempotent instead of churning the index every run |
| **Invisible column** (`Column.Invisible`) | MySQL 8.0.23 / MariaDB 10.3 | stores the column *visible* — the `INVISIBLE` clause is suppressed — + records a downgrade. The modified-column compare ignores the visibility difference below the floor, so re-deploys stay idempotent instead of churning the column every run |
| **Descending index key parts** (`… DESC`) | MySQL 8.0 / MariaDB 10.8 | stores the key part ascending (the engine silently does so anyway) + records a downgrade |
| **Automatic table-data delivery** | MySQL 8.0 | on MariaDB 10.2 uses a recursive-CTE shred (full support); below the MySQL floor, skips delivery with a clear log — use manual data scripts. MariaDB patches whose `JSON_TABLE` keeps string escapes literally (MDEV-27412: 10.6 before 10.6.20, 10.11 before 10.11.10, 11.2 before 11.2.6, 11.4 before 11.4.4, 11.6 before 11.6.2, and every 10.7–10.10, 11.0, 11.1, 11.3 and 11.5 patch) use the same shred, which is slower on large tables |
| **Column `DEFAULT` expression** (a function or expression default, not a literal) | MySQL 8.0.13 (MariaDB: at the 10.2 floor) | **skips the whole column**, not just the default + records a downgrade — see the warning below |
| **Functional / expression index** (a key part that is an expression) | MySQL 8.0.13 (MariaDB: no equivalent at any version) | skips the index + records a downgrade. A multi-valued index (`CAST(... AS ... ARRAY)`) needs MySQL 8.0.17, and below it is skipped the same way |
| **Column SRID restriction** (`SRID n` on a spatial column) | MySQL 8.0.3 (MariaDB: no equivalent at any version) | creates the column without the SRID restriction + records a downgrade |
| **Long unique key** (`UNIQUE ... USING HASH`, extracted from MariaDB 10.4+) | MariaDB 10.4 | refuses the deploy by name before anything is created, under either policy. InnoDB on 10.2/10.3 cannot enforce the key, and skipping it would drop the uniqueness. Only a key too wide for a B-tree is refused (a `TEXT`, `BLOB` or `JSON` column used in full, or a character column over 768 characters); a narrower one is built as a B-tree, as it always was |
| **Application-time period** (`PERIOD FOR`) | MariaDB 10.4.3 (MySQL: no equivalent at any version) | creates the table without the period + records a downgrade |
| **Temporal key** (a unique or primary key with `WithoutOverlaps: true` over a period) | MariaDB 10.5.3 (MySQL: no equivalent at any version) | creates the key over the period's end and start columns, without `WITHOUT OVERLAPS` + records a downgrade |
| **Vector index** (`IndexType: VECTOR`) | MariaDB 11.7 (MySQL: no vector index in the Community server at any version) | skips the index + records a downgrade |
| **Explicit system-time columns** (declared `GeneratedAlways` `RowStart` / `RowEnd` on an existing table that has the implicit pair) | MariaDB 11.7 (MySQL: no system versioning at any version) | keeps the table's hidden `row_start` / `row_end` + records a downgrade. A new table takes the declared columns on every version that has system versioning |
| **Table-level system versioning** (`WITH SYSTEM VERSIONING`) | MariaDB 10.3 (MySQL: no equivalent at any version) | creates an ordinary, non-versioned table + records a downgrade |
| **`SYSTEM_TIME` partitioning by count or with `STARTS`** (a `SYSTEM_TIME` table with no partition list, or with `StartsAt`) | MariaDB 10.5 (MySQL: no equivalent) | creates the versioned table without its `SYSTEM_TIME` partitioning + records a downgrade. MariaDB 10.3 and 10.4 accept only a list that names every partition, which deploys there |
| **`COLLATE` on a generated column** | MariaDB 10.2.37 / 10.3.28 / 10.4.18 / 10.5.9, on each line (MySQL: always) | creates the column in its character set's default collation (the set read from the `Collation` when `CharacterSet` is not declared) + records a downgrade; earlier patches reject the clause, and a redeploy leaves the column as it is |
| **`SYSTEM_TIME` partitioning with `AUTO`** | MariaDB 10.9.1 (MySQL: no equivalent) | creates the partitioning without `AUTO` + records a downgrade: the history is still partitioned, and new history partitions are added by hand |
| **Per-column history exclusion** (`WITHOUT SYSTEM VERSIONING`) | MariaDB 10.3.4 (MySQL: no equivalent at any version) | creates the column without the exclusion + records a downgrade — the column survives, the exclusion does not |
| **Declared sequence** (`Sequences/*.json`) | MariaDB 10.3 (MySQL: no equivalent at any version) | skips the sequence + records a downgrade |
| **Sequence data type** (`DataType` other than `bigint`) | MariaDB 11.5 | creates the sequence as a signed `bigint` + records a downgrade |
| **Persisted server variable** (`Variable` in `ServerSettings.json`) | MySQL 8.0 (MariaDB: no `SET PERSIST` at any version) | sets the variable with `SET GLOBAL`, which takes effect now and is lost at the next restart, and warns that the value reverts; the next deploy after a restart sets it again |

> **A `DEFAULT` expression below MySQL 8.0.13 costs you the column, not the default.** Most degrades in this table relax an aspect and keep the object; this one skips the whole column, so under the default `warn` the deploy completes (exit `1`, outcome `Incomplete`) and a column your package declares is simply not there. If any table targets MySQL below 8.0.13 and uses an expression default, either give it a literal default or set `Target:UnsupportedFeaturePolicy=fail`.

> **"No equivalent at any version" is not the same as "old".** Several rows above are not version gates at all — MySQL has no application-time periods or system versioning at *any* release, and MariaDB has no SRID restriction or functional index at any release. Those degrade on every target of that platform, current versions included, which is why they appear here rather than reading as legacy concerns.

**One more routes through the same policy but is gated on the server's filesystem, not its version.** **Page compression** (`Compression`, MySQL only) needs a data directory on a filesystem that supports hole punching, and MySQL refuses it anywhere else with error 4029 — a Windows data directory, for one. Under `warn` the table is created without its `COMPRESSION` option and the downgrade is recorded; under `fail` the deploy stops. A changed `Compression` on an existing table is applied with `ALTER TABLE`, which compresses the pages written from then on; the pages already there keep theirs until the table is rebuilt.

The version-sensitive catalog reads (CHECK constraints, index visibility) are branched so they parse on the older server too, and integer display widths / FK default actions are normalized on compare so an unchanged table doesn't phantom-modify across versions. The end state is identical — deploy the same package to MySQL 5.7.16 through current, or MariaDB 10.2.13 through current, and you get the same database, minus only the features the target genuinely cannot support (which the deployment summary names).

## MariaDB (MySQL family) — where the native DDL diverges

MariaDB is its own platform (`Platform: MariaDb` in `Product.json`), with its own native DDL generation. It shares dialect kinship and much of the same engine base with MySQL -- close enough that the two are often described together as the "MySQL family" -- but that kinship is dialect similarity, not package portability. You select the platform (`SqlServer`, `PostgreSQL`, `MySQL`, or `MariaDb`), and SchemaSmith emits the correct native DDL for that target; a package built for MySQL does not deploy to MariaDB, and vice versa.

Within that shared family, three DDL surfaces diverge between the two engines:

| Feature | MySQL | MariaDB |
|---------|-------|---------|
| **Invisible indexes** | `INVISIBLE` keyword; visibility read back from `INFORMATION_SCHEMA.STATISTICS.IS_VISIBLE` | No `INVISIBLE` keyword -- an index is hidden with `CREATE INDEX … IGNORED`; visibility read back from the inverted `INFORMATION_SCHEMA.STATISTICS.IGNORED` column (`'YES'` = ignored/invisible) |
| **Invisible columns -- NOT NULL default requirement** | Permits `col INT NOT NULL INVISIBLE` with no `DEFAULT` | Rejects a `NOT NULL INVISIBLE` column with no `DEFAULT` (engine error 4108, "must have a default value") -- give it a `Default`, or leave it nullable. SchemaSmith does not pre-validate this; the engine's own error passes through unmodified |
| **Dropping CHECK constraints** | `ALTER TABLE … DROP CHECK name` (MySQL 8.0.16+) | Rejects `DROP CHECK` -- uses the generic `ALTER TABLE … DROP CONSTRAINT name` |
| **Column-default normalization** | Canonical form -- no normalization needed | `INFORMATION_SCHEMA.COLUMNS.COLUMN_DEFAULT` reports differently: quotes string literals, emits a literal `NULL` marker for a no-default nullable column, and adds parens to function defaults (`current_timestamp()`); SchemaSmith folds these back to the MySQL canonical form so an unchanged column doesn't phantom-modify on every deploy |

SchemaSmith detects each target's platform and emits the right native form automatically -- the divergence above is handled for you, not something you configure.

> **MariaDB 11.4+ default collation — a note for your own SQL.** This one is not about the DDL SchemaSmith generates; it's about comparison SQL *you* write in migration scripts, After Scripts, or `ValidationScript`. MariaDB 11.4 changed the default collation for `utf8mb4` to `utf8mb4_uca1400_ai_ci`. When you compare a string produced at runtime (for example a value derived from `JSON_TABLE`, which takes that new default) against a table column stored under a different collation, MariaDB raises `Illegal mix of collations` rather than coercing. If you hit this on MariaDB 11.4+, add an explicit `COLLATE` to one side of the comparison (e.g. `WHERE t.name = j.name COLLATE utf8mb4_general_ci`) so both operands share a collation. (Distinct from a `latin1` *target database* charset, which SchemaSmith handles internally.)

## Name case on MySQL

MySQL and MariaDB decide whether two names are the same object from the server setting `lower_case_table_names`. SchemaSmith asks the server and follows its answer, so one package deploys the same way whichever setting the target runs.

| Setting | Database and table names | Usual default on |
|---------|--------------------------|------------------|
| `0` | Case-sensitive: `Orders` and `orders` are two tables | Linux |
| `1` | Stored in lowercase; any spelling finds the table | Windows |
| `2` | Stored as declared, compared case-insensitively | macOS |

Column, index, CHECK and foreign-key names are case-insensitive on every setting. When the server holds one of them under a spelling that differs from your package only in case, SchemaSmith keeps the object and its data and converges it to your package's spelling. MySQL renames the index; MariaDB drops and re-creates it instead, because a case-only index rename corrupts the index dictionary on some MariaDB versions. On MariaDB, an index that starts with a foreign key's column keeps its existing spelling, because the engine will not drop an index a foreign key depends on.

**One exception, on older MariaDB patches.** From 10.3 until 10.6.26, 10.11.17 and 11.4.11 (and the series between them, which never received the fix), MariaDB cannot change the case of an index's name while a foreign key needs that index: the statement runs and the old spelling stays. On those versions SchemaSmith leaves such an index under its existing spelling and warns, naming it, rather than rebuilding the table on every deploy to no effect. The index, the key and their data are untouched; only the spelling differs from your package. Upgrade the server to converge it.

A server on setting `1` or `2` has two consequences worth knowing:

- **Extraction:** SchemaTongs run against a server on setting `1` writes lowercase table names, because the server holds no other spelling. Setting `2` keeps the declared spelling.
- **Case-colliding tables:** a template that declares two tables whose names differ only in case is refused (exit code `2`) on a server on setting `1` or `2`, before any database is touched -- the server would hold one table for both. Variants gated by `ShouldApplyExpression` are not a collision. [`--Validate`](validate.md) reports such a pair as `SS-DUP-001` whatever the target.

## Triggers and views on MySQL and MariaDB

Two things a deploy does on this family that the other engines do not, because the engines give no other way:

- **A changed trigger is dropped and created again.** Neither engine can alter a trigger in place, so a trigger script is `DROP TRIGGER IF EXISTS` followed by `CREATE TRIGGER`, and a row written to the table between the two statements is not seen by the trigger. The window is one statement wide and exists only on a deploy that changes the trigger: an unchanged script is not re-run (see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts)). Deploy a trigger change when the table is quiet, or inside the maintenance window the change already needs.
- **A redeployed view belongs to the deploying account.** `CREATE OR REPLACE VIEW` records the account that ran it as the view's `DEFINER`, so a view created by one account and redeployed by another changes definer, and with it whose privileges a `SQL SECURITY DEFINER` view runs under. A view whose script carries an explicit `DEFINER` clause keeps it, provided the deploying account may set it.

## Server settings on MySQL and MariaDB

A MySQL or MariaDB server can be configured in ways that change how SQL is read and how columns and data behave.
SchemaSmith runs its own work under a known setting for each of those, and puts the session back afterwards. Your
scripts (Before, After, Objects, migration scripts and `ValidationScript`) always run under the server's own settings.

| Server setting | What SchemaSmith does |
|---|---|
| `sql_mode` | Creates its procedures and delivers data under your server's mode with the flags that change how SQL text is read taken out: `ANSI_QUOTES`, `PIPES_AS_CONCAT`, `NO_BACKSLASH_ESCAPES`, `IGNORE_SPACE`, the combination modes `ANSI`, `ORACLE`, `MSSQL`, `DB2`, `POSTGRESQL` and `MAXDB`, `NO_KEY_OPTIONS`, `NO_TABLE_OPTIONS`, `NO_FIELD_OPTIONS`, `EMPTY_STRING_IS_NULL`, `SIMULTANEOUS_ASSIGNMENT`, `HIGH_NOT_PRECEDENCE`, `REAL_AS_FLOAT` and `PAD_CHAR_TO_FULL_LENGTH`. Strictness flags such as `STRICT_TRANS_TABLES`, `NO_ZERO_DATE` and `ONLY_FULL_GROUP_BY` stay as your server has them. When the server's mode changes, the next run re-creates the procedures. |
| `explicit_defaults_for_timestamp` | Turned on while tables are created and altered, so a `TIMESTAMP` column gets exactly the default it declares. With it off, the default on MySQL 5.7 and MariaDB before 10.10, the server would invent one. A few MariaDB versions (10.2, 10.3 and early 10.4 to 10.6 patches) do not let a session change it, and MySQL 5.7 lets only an account with `SUPER` change it (a managed service's admin user has no `SUPER`); there the deploy logs a note, and a `TIMESTAMP NOT NULL` column needs its default declared. |
| `time_zone` | DataTongs extracts at `+00:00` and records that on the delivery it configures (`TimeZone`). Delivery uses the recorded zone, so `TIMESTAMP` values arrive unchanged whatever zone either server runs in. A delivery without `TimeZone` runs in the session's zone. |
| `sql_mode` during data delivery | `NO_AUTO_VALUE_ON_ZERO` is added, so a row whose `AUTO_INCREMENT` key is `0` keeps `0`. |
| `sql_require_primary_key` (MySQL), `innodb_force_primary_key` (MariaDB) | SchemaSmith's own tables all have primary keys. Your tables must declare one, because the server refuses any table without it. |
| `sql_generate_invisible_primary_key` (MySQL 8.0.30+) | A table created without a primary key gets the server's invisible `my_row_id` key. Extraction leaves it out, a deploy never drops it, and a primary key you declare replaces it. See [Generated invisible primary keys](table-json.md#generated-invisible-primary-keys-mysql). |
| `information_schema_stats_expiry` (MySQL 8.0+) | Read past for `AUTO_INCREMENT`, on deploy and on extraction, so a stale statistics cache cannot hide the table's current value. |
| `lower_case_table_names` | See [Name case on MySQL](#name-case-on-mysql). |

## Upgrading MySQL or MariaDB under a package

A package that deploys cleanly today can stop deploying after the server is upgraded, because a newer engine refuses
something the older one accepted. SchemaSmith's own DDL is kept to forms every supported version accepts; these are
the changes that reach your declarations and your own scripts. Each was checked on the version named unless it says
"release notes".

**MySQL**

| From | What changes | What to do |
|---|---|---|
| 8.4 | `AUTO_INCREMENT` on a `FLOAT` or `DOUBLE` column is refused (`1063 Incorrect column specifier`). | Make the column an integer type. |
| 8.4 | `SET_USER_ID` is gone; setting another account as a routine's or view's `DEFINER` needs `SET_ANY_DEFINER`, and naming an account that does not exist needs `ALLOW_NONEXISTENT_DEFINER` (8.2 per release notes). | Grant the deploying account the new privilege if your scripts carry `DEFINER` clauses. |
| 8.4 | A foreign key whose related columns are not a whole primary or unique key is refused while `restrict_fk_on_non_standard_key` is on, its default (`6125`). | `--Validate` warns (`SS-FK-008`); point the key at a whole key. |
| 8.4.11 | With `sql_require_primary_key` on, a table whose only key is `UNIQUE` over `NOT NULL` columns is accepted (8.0 refuses it). | Nothing; on 8.0 such a table still needs a primary key. |
| 9.6 | `MD5()`, `SHA1()` and `SHA()` are removed (checked on 9.7: `1305 FUNCTION ... does not exist`). | `--Validate` warns where a column, check, index or partitioning expression calls one (`SS-COL-004`); use `SHA2()`. Your own scripts need the same change. |
| 9.7 | `enable_cascade_triggers` exists, off by default: triggers do not fire for rows changed by a foreign key's cascade. | Nothing changes unless it is turned on, and then a cascade fires triggers it did not before. |
| 9.5 | `INTERPRET_UTF8_AS_UTF8MB4` is an `sql_mode` flag; with it set, a declared `utf8` means `utf8mb4`. | SchemaSmith writes a declared `utf8` as `utf8mb3`, so the columns it creates keep the character set the package declares. In your own scripts `utf8` means `utf8mb4` while the flag is set. |
| 9.7 | A stricter row-size check refuses some very wide tables (release notes). | Split the table or move wide columns to `TEXT`/`BLOB`. |
| current patches | Widening an indexed column past 767 bytes on a `COMPACT` or `REDUNDANT` row format is refused (`1071`; 8.0.46, 8.4.11, 9.7.2); older patches allowed it. | Use `DYNAMIC` (the default) or keep the column narrow enough. |
| 8.0.29 | Before it, from 8.0.23, the catalog leaves an invisible column out of a foreign key's column list, so extraction writes the key short. | Extract from 8.0.29 or later. |
| 8.0.23 | Before it, the catalog shows no default for a `TEXT`, `BLOB` or `JSON` column whose default is an expression such as `('x')` (checked on 8.0.22): extraction writes no default, and every deploy re-applies the declared one with `MODIFY COLUMN`. | Run 8.0.23 or later, or give the default to a `VARCHAR` column instead. |
| 8.0.23 | Before it, inside a stored procedure or function, `SET @v := (SELECT ...)` gives `NULL` from its second run in a session on 8.0.22 (checked on 8.0.22; 8.0.21 is correct). | Nothing for SchemaSmith's own routines. In yours, write `SELECT (SELECT ...) INTO @v`. |
| 8.0.21 | Before it, `JSON_TABLE` misreads scalars: a JSON `null` into a number column fails the insert under strict mode (before 8.0.20), into a text column it becomes the text `null`, and an integer of 2³¹ or more wraps with no warning (before 8.0.13). | Nothing for data delivery, which reads each value as JSON on those patches and converts it itself, including in a DataTongs script generated on a later MySQL: SchemaQuench rewrites its row source when it runs the script there. Your own `JSON_TABLE` scripts need the same care. |
| 8.0.14 | Before it, the catalog reports a foreign key's referenced column in lowercase. | Nothing: extraction and rebuilds look the column up and keep its declared case. |
| 8.0.12 | From it, a plain index on a geometry column is created `SPATIAL`; on 8.0.11 it is a `BTREE` prefix index (checked on 8.0.11 and 8.0.22). | Declare the index `SPATIAL` to get the same index on every patch. |
| 8.0.41 | Patches before it carry engine fixes for changes SchemaSmith makes: expression defaults added or changed by `ALTER TABLE` (8.0.19, 8.0.22, 8.0.24), a collation change under a unique index (8.0.20), views over views or using `ROLLUP` (8.0.24, 8.0.26), `INSTANT` column changes (8.0.30, 8.0.31), and rows lost by an `INPLACE` rebuild (8.0.41) (release notes). | Run the latest 8.0 patch you can. On an older one, check its release notes for the features you use. |

`VALUES()` inside `ON DUPLICATE KEY UPDATE` is deprecated (warning `1287`) but still runs through 26.7; SchemaSmith's own
scripts use it.

**MariaDB**

| From | What changes | What to do |
|---|---|---|
| 11.4 | The default `utf8mb4` collation is `utf8mb4_uca1400_ai_ci` (Debian and Ubuntu packages from 11.3.2). | See the collation note under [MariaDB (MySQL family)](#mariadb-mysql-family--where-the-native-ddl-diverges); an extraction carries it, see [SchemaTongs](schematongs.md#deploying-an-extraction-to-an-older-server). |
| 11.8 | `innodb_snapshot_isolation` is on by default: a transaction that reads a row another transaction changed after its snapshot gets error `1020` instead of reading past it. | Retry such transactions in your own scripts, or turn the setting off. |
| 11.8 | A column with `CHARACTER SET x COMPRESSED` is refused; `COMPRESSED CHARACTER SET x` still works. | Reorder it in your scripts. SchemaSmith writes the type, with any `COMPRESSED`, before the character set. |
| 12.3 | `CONVERSION` and `TO_DATE` are reserved words: a table or column of that name must be quoted. | The DDL SchemaSmith writes quotes table and column names; quote them in your scripts. |

---

## Concurrent DDL

On MySQL and MariaDB, a catalog read can open the tables it covers, and one that another session is changing at that moment fails the read with error 1684. SchemaSmith's own steps run again when that happens, up to [`Target:ContentionRetryAttempts`](schemaquench.md) times; DDL that keeps running on the server for that long can still exhaust them and fail the deploy. Some of these reads cover every database on the server, so the DDL need not be in the database being deployed. Your own scripts and data delivery are not retried.

## Related Documentation

- [SchemaQuench Reference](schemaquench.md) -- Deployment behavior, settings and the deploy sequence
- [Table JSON Reference](table-json.md) -- The table features the version gates apply to
- [Declared Objects Reference](declared-objects.md) -- Sequences, types, events and views, and their version gates
- [Configuration Reference](configuration.md) -- Shared configuration system, CLI switches, environment variables

- [How We Test](how-we-test.md) -- Every engine version in the CI matrix, and the versions tested outside it
