# SchemaSmith Feature List

Everything SchemaSmith does, by engine, on one page. The [end-user documentation](end-user/README.md) explains *how* each feature works; this page is the *what* -- a flat inventory to scan when you are evaluating, comparing, or checking whether something is in the box.

**Legend:** `✓` supported · `✗` the engine has it, SchemaSmith does not manage it · `n/a` the engine has no such feature

**Version-gated** in a Notes cell means the feature needs a minimum engine version. Below that version SchemaSmith deploys the object without the feature and records a downgrade, or refuses, as you choose with `UnsupportedFeaturePolicy`. The versions are in [Engine Version Compatibility](end-user/reference/engine-compatibility.md) and are not repeated here.

## Platform & Tool Coverage

SchemaSmith is four command-line tools. All four work with all four supported engines, from one schema-package format. A package targets one engine, named by `Platform` in its `Product.json`.

| Tool | Description | SQL Server | PostgreSQL | MySQL | MariaDB |
|---|---|:---:|:---:|:---:|:---:|
| SchemaQuench | Deploys a schema package to its target databases | ✓ | ✓ | ✓ | ✓ |
| SchemaTongs | Extracts a live database into a schema package | ✓ | ✓ | ✓ | ✓ |
| DataTongs | Extracts table data into content files and merge scripts | ✓ | ✓ | ✓ | ✓ |
| SchemaShears | Carves a patch package out of a full package | ✓ | ✓ | ✓ | ✓ |

**Database engines:** SQL Server 2008 and later (database compatibility level 100 and later); PostgreSQL 12 and later; MySQL 5.7.16 and later on the 5.7 line and 8.0.11 and later on the 8.0 line; MariaDB 10.2.13 and later. A server below the floor is refused before anything runs. See [Engine Version Compatibility](end-user/reference/engine-compatibility.md) for the range and [How We Test](end-user/reference/how-we-test.md) for the versions each release is run against.
**Operating systems:** Windows, Linux, macOS -- x64 and ARM64.
**Runtime:** self-contained .NET 10 executables. No .NET runtime to install.

## Object Type Support

Every kind of database object a package can hold. A **declared** object is a JSON file: SchemaQuench compares it with the database on every deploy and changes only what differs. A **scripted** object is a `.sql` file in the object type's folder, run by the deploy. Reference: [Schema Packages](end-user/reference/schema-packages.md#default-folders), [Table JSON](end-user/reference/table-json.md), [Declared Objects](end-user/reference/declared-objects.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Tables | ✓ | ✓ | ✓ | ✓ | Declared; `Tables/*.json`, with columns, indexes, keys and constraints |
| Indexed views | ✓ | n/a | n/a | n/a | Declared; `Indexed Views/*.json` |
| Materialized views | n/a | ✓ | n/a | n/a | Declared; `Materialized Views/*.json` |
| Sequences | ✓ | ✓ | n/a | ✓ | Declared (`Sequences/*.json`) or scripted. Attributes converge; the current value is never touched. Version-gated on SQL Server and MariaDB |
| Domain types | n/a | ✓ | n/a | n/a | Declared (`Domain Types/*.json`) or scripted. Constraints, default and nullability converge; a base-type change is refused |
| Enum types | n/a | ✓ | n/a | n/a | Declared (`Enum Types/*.json`) or scripted. Values are added in declared order; a removed value is reported, never removed |
| Scheduled events | n/a | n/a | ✓ | ✓ | Declared (`Events/*.json`) or scripted |
| Views | ✓ | ✓ | ✓ | ✓ | Scripted; `Views/` |
| Schema-bound views and functions | ✓ | n/a | n/a | n/a | Scripted; `SchemaBound Views/`, `SchemaBound Functions/`, deployed after the tables |
| Stored procedures | ✓ | ✓ | ✓ | ✓ | Scripted; `Procedures/` |
| Functions | ✓ | ✓ | ✓ | ✓ | Scripted; `Functions/` |
| Table triggers | ✓ | ✓ | ✓ | ✓ | Scripted; `Triggers/`, deployed after the tables |
| Database DDL triggers | ✓ | n/a | n/a | n/a | Scripted; `DDLTriggers/` |
| Event triggers | n/a | ✓ | n/a | n/a | Scripted; `Event Triggers/` |
| Schemas | ✓ | ✓ | n/a | n/a | Scripted; `Schemas/`. On MySQL and MariaDB a schema is the database |
| User-defined data types and table types | ✓ | n/a | n/a | n/a | Scripted; `DataTypes/` |
| Composite types | n/a | ✓ | n/a | n/a | Scripted; `Composite Types/` |
| Range types | n/a | ✓ | n/a | n/a | Scripted; `Range Types/` |
| Full-text catalogs | ✓ | n/a | n/a | n/a | Scripted; `FullTextCatalogs/` |
| Full-text stop lists | ✓ | n/a | n/a | n/a | Scripted; `FullTextStopLists/` |
| XML schema collections | ✓ | n/a | n/a | n/a | Scripted; `XMLSchemaCollections/` |
| Synonyms | ✓ | n/a | n/a | n/a | Scripted; `Synonyms/` |
| Security policies | ✓ | n/a | n/a | n/a | Scripted; `SecurityPolicies/`. PostgreSQL row-level security is declared on the table (see Table Features) |
| Aggregates | n/a | ✓ | n/a | n/a | Scripted; `Aggregates/` |
| Trigger functions | n/a | ✓ | n/a | n/a | Scripted; `Trigger Functions/` |
| Window functions | n/a | ✓ | n/a | n/a | Scripted; `Window Functions/` |
| Rules | n/a | ✓ | n/a | n/a | Scripted; `Rules/` |
| Collations | n/a | ✓ | n/a | n/a | Scripted; `Collations/` |
| Text search configurations | n/a | ✓ | n/a | n/a | Scripted; `Text Search Configurations/`, with the dictionaries they map to |
| Operators | n/a | ✓ | n/a | n/a | Scripted; `Operators/` |
| Casts | n/a | ✓ | n/a | n/a | Scripted; `Casts/` |
| Publications | n/a | ✓ | n/a | n/a | Scripted; `Publications/` |
| Extensions | n/a | ✓ | n/a | n/a | Scripted, in a folder you declare. See [PostgreSQL Extensions](end-user/reference/schema-packages.md#postgresql-extensions) |
| Packages | n/a | n/a | n/a | ✓ | Scripted; `Packages/`, a package and its body in one file. Version-gated |
| Prerequisites | ✓ | n/a | n/a | n/a | Scripted; `Prerequisites/` holds what a package needs but does not model, such as Always Encrypted keys and partition functions and schemes |
| Server-level objects | ✓ | n/a | n/a | n/a | Scripted product folders: server triggers, Agent operators, jobs and alerts, server audits, Extended Events sessions. See [Server objects](end-user/reference/schematongs.md#server-objects-sql-server) |
| Server and database settings | ✓ | ✓ | ✓ | ✓ | Declared; `ServerSettings.json`, `DatabaseSettings.json` (see Server and Database Settings) |

## Table Features

Table-level options beyond columns, indexes and constraints. Engine-specific properties live on that engine's table type and appear only in that engine's JSON schema. Reference: [Table JSON](end-user/reference/table-json.md#platform-specific-table-properties).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Table rename | ✓ | ✓ | ✓ | ✓ | `OldName` on the table; renamed in place, rows kept |
| Table description | ✓ | ✓ | ✓ | ✓ | `Description`: `MS_Description`, `COMMENT ON TABLE`, or the table `COMMENT`. See [Descriptions](end-user/reference/table-json.md#descriptions) |
| Conditional table | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression`, with `VariantName` for alternative definitions of one table |
| Custom properties | ✓ | ✓ | ✓ | ✓ | `Extensions` on every component. See [Custom Properties](end-user/reference/custom-properties.md) |
| Declarative data delivery | ✓ | ✓ | ✓ | ✓ | `DataDelivery` on the table (see SchemaQuench -- Data Delivery) |
| Drop protection | ✓ | ✓ | ✓ | ✓ | `PreventDrop`; sticky, survives the table leaving the package |
| Per-table drop overrides | ✓ | ✓ | ✓ | ✓ | `Drop…RemovedFromProduct` on the table can turn a drop off for that table |
| Per-table rebuild policy | ✓ | ✓ | ✓ | ✓ | `RebuildPolicy` on the table |
| Per-table online apply | ✓ | ✓ | ✓ | ✓ | `OnlineApply` on the table |
| Schema placement | ✓ | ✓ | n/a | n/a | `Schema`; defaults `dbo` and `public` |
| Data compression | ✓ | n/a | n/a | n/a | `CompressionType`: NONE, ROW, PAGE, or MIXED to leave it as it is |
| XML compression | ✓ | n/a | n/a | n/a | `XmlCompression` on the table, index and XML index. Version-gated |
| Temporal tables (system-versioned) | ✓ | n/a | n/a | n/a | `IsTemporal`, with `HistoryTableSchema`, `HistoryTableName`, `HistoryRetentionPeriod` and named period columns. Version-gated |
| System-versioned tables | n/a | n/a | n/a | ✓ | `IsSystemVersioned`; removing versioning is refused, because it would purge history. Version-gated. See [System-versioned tables](end-user/reference/configuration.md#system-versioned-tables-mariadb) |
| Application-time periods | n/a | n/a | n/a | ✓ | `Periods` (`PERIOD FOR`). Version-gated |
| Change data capture | ✓ | n/a | n/a | n/a | `EnableCDC`, `CdcFilegroup`, `CdcSupportsNetChanges`, `CdcIndexName`. Needs CDC enabled on the database |
| Change tracking | ✓ | n/a | n/a | n/a | `EnableChangeTracking`, `TrackColumnsUpdated`. Needs Change Tracking enabled on the database |
| Memory-optimized tables | ✓ | n/a | n/a | n/a | `MemoryOptimized`, `Durability`; indexes are declared inline. Constraints and computed columns on one are version-gated |
| Graph tables | ✓ | n/a | n/a | n/a | `GraphType` Node or Edge; `EdgeConstraints`. Version-gated |
| Ledger tables | ✓ | n/a | n/a | n/a | `Ledger` AppendOnly or Updatable; `LedgerView`. Version-gated |
| FILESTREAM | ✓ | n/a | n/a | n/a | `FileStreamFileGroup` on the table, `FileStream` on the column |
| Filegroup placement | ✓ | n/a | n/a | n/a | `FileGroup`, `TextImageFileGroup`; names only |
| Partition scheme placement | ✓ | n/a | n/a | n/a | `PartitionScheme` and `PartitionColumn` on a table or index place it on a partition scheme, by name. The partition function and scheme themselves are scripts in `Prerequisites/` |
| Declared partitions | n/a | ✓ | ✓ | ✓ | `Partitioning` on the table carries the partition key and the partitions. PostgreSQL: sub-partitions included; partitions are created and added, never moved. MySQL and MariaDB: RANGE, LIST, HASH, KEY, their LINEAR and COLUMNS forms, and subpartitioning. SQL Server defines partitions in a scheme, not in the table: see the row above |
| History partitioning | n/a | n/a | n/a | ✓ | `Partitioning` with `Method: SYSTEM_TIME` on a system-versioned table. Version-gated |
| Row-level security | n/a | ✓ | n/a | n/a | `RowLevelSecurity`, `ForceRowLevelSecurity`, and declared `Policies` |
| Replica identity | n/a | ✓ | n/a | n/a | `ReplicaIdentity`, `ReplicaIdentityIndex` |
| Persistence (unlogged) | n/a | ✓ | n/a | n/a | `PersistenceType` |
| Table access method | n/a | ✓ | n/a | n/a | `AccessMethod`. Changing it on an existing table is version-gated |
| Tablespace placement | n/a | ✓ | ✓ | n/a | PostgreSQL `Tablespace`; MySQL general `Tablespace`. Applied at create; a move is refused |
| Table fill factor | n/a | ✓ | n/a | n/a | `FillFactor` on the table |
| Fill-factor reconciliation | ✓ | ✓ | n/a | n/a | `UpdateFillFactor` on the template, table or index; any level turns it on |
| Storage engine | n/a | n/a | ✓ | ✓ | `Engine`; a new table is InnoDB when it is omitted |
| Row format | n/a | n/a | ✓ | ✓ | `RowFormat`; `KeyBlockSize` with a compressed row format |
| Table character set and collation | n/a | n/a | ✓ | ✓ | `CharacterSet`, `Collation` |
| Auto-increment seed | n/a | n/a | ✓ | ✓ | `AutoIncrementValue`; raised, never lowered |
| Page compression | n/a | n/a | ✓ | ✓ | MySQL `Compression`; MariaDB `PageCompressed`, `PageCompressionLevel` |
| At-rest table encryption | n/a | n/a | ✓ | ✓ | MySQL `Encryption`; MariaDB `Encrypted`, `EncryptionKeyId` |
| Data-directory placement | n/a | n/a | ✓ | ✓ | `DataDirectory`. Applied at create; a move is refused |
| Generated invisible primary key | n/a | n/a | ✓ | n/a | The server's `my_row_id` key is left out of extraction and never dropped; a declared primary key replaces it |

## Column Features

Column attributes. `DataType` is passed to the engine as written, so any type the engine accepts can be declared. Reference: [Table JSON -- Columns](end-user/reference/table-json.md#columns).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Data type, nullability, default | ✓ | ✓ | ✓ | ✓ | `DataType`, `Nullable`, `Default` |
| Engine type synonyms | ✓ | ✓ | ✓ | ✓ | A column declared with another spelling of its type (`INTEGER`, `BOOLEAN`, `character varying`, …) is not changed again on the next deploy |
| Column rename | ✓ | ✓ | ✓ | ✓ | `OldName` on the column |
| Column description | ✓ | ✓ | ✓ | ✓ | `Description` |
| Conditional column | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression`, `VariantName` |
| Identity / auto-increment | ✓ | ✓ | ✓ | ✓ | SQL Server: in `DataType` (`INT IDENTITY(1,1)`). PostgreSQL: `Generated` (`GENERATED ALWAYS AS IDENTITY` or `BY DEFAULT`, with sequence options). MySQL and MariaDB: `AutoIncrement: true`, or in `DataType` |
| Computed / generated columns | ✓ | ✓ | ✓ | ✓ | SQL Server `ComputedExpression`, with `Persisted`; the others `GenerationExpression`. PostgreSQL stored, and `Virtual` (version-gated); MySQL and MariaDB `Generated` STORED or VIRTUAL |
| Column-level check | ✓ | ✓ | ✗ | ✓ | `CheckExpression`. MySQL extracts and deploys checks at table level only |
| Column collation | ✓ | ✓ | ✓ | ✓ | `Collation` |
| Column character set | n/a | n/a | ✓ | ✓ | `CharacterSet` |
| Default expressions | ✓ | ✓ | ✓ | ✓ | Version-gated on MySQL |
| Backfill existing rows | ✓ | n/a | n/a | n/a | `BackfillExistingRows` fills a new nullable column from its `Default`; the other engines do this themselves |
| Sparse columns and column sets | ✓ | n/a | n/a | n/a | `Sparse`, `IsColumnSet` |
| Dynamic data masking | ✓ | n/a | n/a | n/a | `DataMaskFunction`. Version-gated |
| Always Encrypted | ✓ | n/a | n/a | n/a | `EncryptionType`, `EncryptionKey`, `EncryptionAlgorithm`. Version-gated |
| ROWGUIDCOL | ✓ | n/a | n/a | n/a | In `DataType` |
| ANSI padding | ✓ | n/a | n/a | n/a | `AnsiPadding: false` keeps a legacy unpadded column |
| Hidden and generated-always columns | ✓ | n/a | n/a | ✓ | SQL Server `GeneratedAlways` and `Hidden` for temporal period and ledger columns; MariaDB `GeneratedAlways` for explicit system-time columns |
| Invisible columns | n/a | n/a | ✓ | ✓ | `Invisible`. Version-gated |
| Per-column history exclusion | n/a | n/a | n/a | ✓ | `WithoutSystemVersioning`. Version-gated |
| Column SRID restriction | n/a | n/a | ✓ | n/a | `Srid`. Version-gated |
| ON UPDATE CURRENT_TIMESTAMP | n/a | n/a | ✓ | ✓ | `OnUpdateCurrentTimestamp` |
| TOAST storage strategy | n/a | ✓ | n/a | n/a | `Storage` |
| Per-column compression | n/a | ✓ | n/a | n/a | `Compression`. Version-gated |

## Index Features

Index shape, options and the engine-specific index kinds. Reference: [Table JSON -- Indexes](end-user/reference/table-json.md#indexes).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Primary key | ✓ | ✓ | ✓ | ✓ | `PrimaryKey: true` on the index entry |
| Unique index | ✓ | ✓ | ✓ | ✓ | `Unique: true` |
| Unique constraint | ✓ | ✓ | ✓ | ✓ | `UniqueConstraint: true` |
| Sort direction per column | ✓ | ✓ | ✓ | ✓ | In `IndexColumns`. Descending key parts are version-gated on MySQL and MariaDB |
| Index description | ✓ | ✓ | ✓ | ✓ | `Description` |
| Conditional index | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression`, `VariantName` |
| Clustered index | ✓ | ✓ | n/a | n/a | `Clustered`. On PostgreSQL it marks the table's cluster index (`CLUSTER ON`) |
| Filtered / partial index | ✓ | ✓ | n/a | n/a | `FilterExpression` |
| Included (covering) columns | ✓ | ✓ | n/a | n/a | `IncludeColumns` |
| Index fill factor | ✓ | ✓ | n/a | n/a | `FillFactor` |
| Index compression | ✓ | n/a | n/a | n/a | `CompressionType`, `XmlCompression` |
| Columnstore index | ✓ | n/a | n/a | n/a | `ColumnStore`, clustered or nonclustered, with `Order` for an ordered one. Version-gated |
| Hash index | ✓ | ✓ | ✓ | ✓ | SQL Server `BucketCount` on a memory-optimized table; PostgreSQL `AccessMethod: hash`; MySQL and MariaDB `IndexType: HASH` |
| Index access method | n/a | ✓ | n/a | n/a | `AccessMethod`: btree, hash, gin, gist, brin, spgist, and extension methods such as `hnsw` and `ivfflat` |
| Index storage parameters | n/a | ✓ | n/a | n/a | `StorageParameters`, an open map of the `WITH (...)` options |
| Index type | n/a | n/a | ✓ | ✓ | `IndexType`: BTREE, HASH, FULLTEXT, SPATIAL; VECTOR on MariaDB |
| Invisible / ignored index | n/a | n/a | ✓ | ✓ | `Visible`. Version-gated |
| Functional / expression index | n/a | ✓ | ✓ | n/a | An expression key part in `IndexColumns`. Version-gated on MySQL. On SQL Server and MariaDB, index a computed or generated column instead |
| NULLS NOT DISTINCT | n/a | ✓ | n/a | n/a | `NullsNotDistinct`. Version-gated |
| Temporal key (WITHOUT OVERLAPS) | n/a | ✓ | n/a | ✓ | `WithoutOverlaps`. Version-gated |
| Deferrable key | n/a | ✓ | n/a | n/a | `Deferrable`, `InitiallyDeferred` on a primary key or unique constraint |
| Ignore duplicate key, pad index | ✓ | n/a | n/a | n/a | `IgnoreDuplicateKey`, `PadIndex` |
| Disabled index | ✓ | n/a | n/a | n/a | `Disabled` |
| Index filegroup and partition placement | ✓ | n/a | n/a | n/a | `FileGroup`, `PartitionScheme`, `PartitionColumn` |
| Index tablespace | n/a | ✓ | n/a | n/a | `Tablespace`. Applied at create; a move is refused |
| Graph pseudo-column keys | ✓ | n/a | n/a | n/a | `$node_id`, `$edge_id`, `$from_id`, `$to_id` in `IndexColumns` |
| Full-text index | ✓ | ✓ | ✓ | ✓ | SQL Server `FullTextIndex` (catalog, key index, change tracking, stop list); PostgreSQL a gin index over a `tsvector`; MySQL and MariaDB `FullTextIndexes`, several per table, with `Parser` |
| Spatial index | ✓ | ✓ | ✓ | ✓ | SQL Server `SpatialIndexes` (tessellation, bounding box, grids); PostgreSQL a gist index (PostGIS); MySQL and MariaDB `IndexType: SPATIAL` |
| XML index | ✓ | n/a | n/a | n/a | `XmlIndexes`: primary, secondary (VALUE, PATH, PROPERTY), selective and secondary selective. Selective ones are version-gated |
| JSON index | ✓ | n/a | n/a | n/a | `JsonIndexes`. Version-gated. The other engines index JSON through an ordinary index |
| Vector index | ✗ | ✓ | n/a | ✓ | PostgreSQL through pgvector's access methods; MariaDB `IndexType: VECTOR` with `M` and `Distance` (version-gated). SQL Server vector indexes are left alone on deploy and extraction |
| Statistics | ✓ | ✓ | n/a | n/a | `Statistics`. SQL Server: columns, sample size, filter. PostgreSQL: extended statistics, with `StatisticsTarget` and expression statistics version-gated |
| Unknown-index cleanup | ✓ | ✓ | ✓ | ✓ | `DropUnknownIndexes`, off by default |

## Constraint Features

Keys and constraints. Reference: [Foreign Keys](end-user/reference/table-json.md#foreign-keys), [Check Constraints](end-user/reference/table-json.md#check-constraints), [Exclude Constraints](end-user/reference/table-json.md#exclude-constraints-postgresql).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Foreign keys | ✓ | ✓ | ✓ | ✓ | `ForeignKeys`; multi-column keys as comma lists in `Columns` and `RelatedColumns` |
| Referential actions | ✓ | ✓ | ✓ | ✓ | `DeleteAction`, `UpdateAction` are passed to the engine as written, so each engine takes the actions it supports (NO ACTION, CASCADE, SET NULL, SET DEFAULT, RESTRICT). MySQL and MariaDB compare RESTRICT and NO ACTION as one rule |
| Foreign keys to another schema or database | ✓ | ✓ | ✓ | ✓ | `RelatedTableSchema`: a schema on SQL Server and PostgreSQL, another database on MySQL and MariaDB |
| Table-level check constraints | ✓ | ✓ | ✓ | ✓ | `CheckConstraints`. Version-gated on MySQL and MariaDB |
| Not-enforced constraints | ✓ | ✓ | ✓ | n/a | `Enforced: false` on a check or (SQL Server, PostgreSQL) a foreign key. Version-gated on PostgreSQL and MySQL |
| Unvalidated constraints | ✓ | ✓ | n/a | n/a | `Validated: false` (`WITH NOCHECK`, `NOT VALID`) |
| NOT FOR REPLICATION | ✓ | n/a | n/a | n/a | `NotForReplication` on a foreign key or check |
| Deferrable foreign keys | n/a | ✓ | n/a | n/a | `Deferrable`, `InitiallyDeferred` |
| Foreign key match type | n/a | ✓ | n/a | n/a | `MatchType` |
| SET NULL over a column subset | n/a | ✓ | n/a | n/a | `SetNullColumns`. Version-gated |
| NO INHERIT check | n/a | ✓ | n/a | n/a | `NoInherit` |
| Exclusion constraints | n/a | ✓ | n/a | n/a | `ExcludeConstraints`, with access method, filter, included columns and deferral |
| Edge constraints | ✓ | n/a | n/a | n/a | `EdgeConstraints` on a graph edge table. Version-gated |
| Constraint descriptions | n/a | ✓ | n/a | n/a | `Description` on a foreign key, check or exclusion constraint (`COMMENT ON CONSTRAINT`) |
| Conditional constraints | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression`, `VariantName` |
| Check style on extraction | ✓ | ✓ | n/a | n/a | `CheckConstraintStyle`: ColumnLevel or TableLevel. MySQL always extracts table-level; MariaDB puts a check named after its column on the column |

## Programmable Object Features

How scripted objects are deployed. Reference: [SchemaQuench](end-user/reference/schemaquench.md#dependency-retry-loop).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Dependency retry loop | ✓ | ✓ | ✓ | ✓ | Object scripts need no file-name ordering: a script that fails for a missing dependency is retried after the others |
| Unchanged scripts are skipped | ✓ | ✓ | ✓ | ✓ | A script runs again only when its text changed or its object was changed on the server. `Target:SkipUnchangedObjects`; `[ALWAYS]` or a `-- SchemaSmith: AlwaysRun` comment opts a script out |
| Indexed views compared, not re-run | ✓ | n/a | n/a | n/a | Declared; an index-only change does not rebuild the view |
| Materialized views compared, not re-run | n/a | ✓ | n/a | n/a | Declared; an index-only change does not rebuild the view |
| Schema-bound dependents dropped and put back | ✓ | n/a | n/a | n/a | A module blocked by a schema-bound dependent is changed, and its declared dependents are restored in the same run. `DropSchemaBoundDependents` for column changes |
| Permissions preserved across a replacement | ✓ | ✓ | ✓ | ✓ | Grants, owner and descriptions on a rebuilt table or re-created view are carried across; on MySQL and MariaDB, a routine's grants |
| Signed modules re-signed | ✓ | n/a | n/a | n/a | A changed module is signed again where the key allows it; otherwise the run warns by name |
| Runtime skip from inside a script | ✓ | ✓ | ✓ | ✓ | A script that raises `SCHEMASMITH: SHOULD NOT APPLY` is skipped, not failed |
| Idempotency check | ✓ | ✓ | ✓ | ✓ | `RunScriptsTwice` runs object scripts twice, for CI |
| Module syntax on extraction | ✓ | n/a | n/a | n/a | `ShouldCast:ModuleSyntax`: `CreateOrAlter`, or `Legacy` for servers without `CREATE OR ALTER` |

## SchemaQuench -- Deployment

The deploy tool. It compares each declared object with the database and changes only what differs, runs scripts in ordered slots, and works across many databases and schemas at once. Reference: [SchemaQuench](end-user/reference/schemaquench.md), [Schema Packages](end-user/reference/schema-packages.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| State-based table deployment | ✓ | ✓ | ✓ | ✓ | Tables, columns, indexes, constraints and keys are created, altered and dropped to match the package |
| Quench slots | ✓ | ✓ | ✓ | ✓ | Eight template slots (Setup, Before, Objects, BetweenTablesAndKeys, AfterTablesScripts, AfterTablesObjects, TableData, After) and two product slots (Before, After); `None` parks a folder |
| Custom script folders | ✓ | ✓ | ✓ | ✓ | `ScriptFolders` on `Template.json` and `Product.json` |
| Conditional folders | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression` on a script folder, evaluated per target |
| Conditional components | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression` on tables, columns, indexes, keys, constraints, declared objects and deliveries |
| Run-once migration scripts | ✓ | ✓ | ✓ | ✓ | Tracked per product, template and schema; `TrackRunOnceMigrations`, `PruneObsoleteMigrationTracking` |
| `[ALWAYS]` scripts | ✓ | ✓ | ✓ | ✓ | A file name ending `[ALWAYS]` runs on every deploy |
| Multiple templates per product | ✓ | ✓ | ✓ | ✓ | `TemplateOrder`; each template finds its databases with `DatabaseIdentificationScript` |
| Registry-driven target discovery | ✓ | ✓ | ✓ | ✓ | `IdentificationDatabase` runs the discovery query against a registry database |
| Schema templates | ✓ | ✓ | n/a | n/a | One template deployed to many schemas in a database: `SchemaIdentificationScript`, `{{SchemaName}}`, `CreateSchemaIfMissing`. A foreign key or type that names one of the template's own tenants is warned of when the tenants are discovered |
| Target filters | ✓ | ✓ | ✓ | ✓ | `Target:Templates`, `Target:Databases`; `Target:Schemas` on SQL Server and PostgreSQL |
| Per-environment target lists | ✓ | ✓ | ✓ | ✓ | `Target:TemplateTargets` supplies a template's databases and schemas, with `CreateIfMissing` |
| Parallel deployment | ✓ | ✓ | ✓ | ✓ | `MaxThreads` 1--20 across databases and schemas; `AllowParallel` per schema template |
| Failure isolation | ✓ | ✓ | ✓ | ✓ | `ContinueOnDatabaseFailure`, `ContinueOnSchemaFailure` |
| Secondary servers | ✓ | n/a | n/a | n/a | `Target:SecondaryServers` deploys to Availability Group secondaries in parallel; `ServerToQuench` on a folder or template |
| Read-only database handling | ✓ | ✓ | ✓ | ✓ | `SkipIfReadOnly` skips a read-only database, with a log line |
| Empty-target guard | ✓ | ✓ | ✓ | ✓ | `RequireAtLeastOneTarget` fails a template whose discovery finds nothing |
| Server and baseline validation | ✓ | ✓ | ✓ | ✓ | `ValidationScript`, `BaselineValidationScript` |
| Version stamp | ✓ | ✓ | ✓ | ✓ | `VersionStampScript` on the product and the template |
| Minimum version gate | ✓ | ✓ | ✓ | ✓ | `MinimumVersion` in `Product.json` stops the run before any target is touched |
| Version-adaptive DDL | ✓ | ✓ | ✓ | ✓ | The deploy uses the form each target's version supports. See [Engine Version Compatibility](end-user/reference/engine-compatibility.md#version-adaptive-code-generation) |
| Unsupported-feature policy | ✓ | ✓ | ✓ | ✓ | `Target:UnsupportedFeaturePolicy`: `warn` deploys without the feature and records it; `fail` stops |
| Index-only deployment | ✓ | ✓ | ✓ | ✓ | `IndexOnlyTableQuenches` manages indexes on tables you do not own |
| Structure-only and data-only toggles | ✓ | ✓ | ✓ | ✓ | `UpdateTables`, `DeliverData` |
| Partial-package deployments | ✓ | ✓ | ✓ | ✓ | A data fix or patch deploys a subset of a product. See [Data Fixes](end-user/reference/schemaquench.md#partial-package-deployments-data-fixes) |
| Table rebuild policy | ✓ | ✓ | ✓ | ✓ | `RebuildPolicy` (Never, Always, Threshold, `OnOrderMismatch`) on the table, template, product or environment. See [RebuildPolicy](end-user/reference/configuration.md#rebuildpolicy) |
| Online apply | ✓ | ✓ | ✓ | ✓ | `OnlineApply`: Off, Prefer or Require, for the engine's lower-lock forms of index and column changes. Which changes have an online form is version-gated. See [OnlineApply](end-user/reference/configuration.md#onlineapply) |
| Resumable index builds | ✓ | n/a | n/a | n/a | `OnlineApplyMaxDuration`. Version-gated |
| System-versioning history alter | n/a | n/a | n/a | ✓ | `SystemVersioningAlterHistory: KEEP` lets a column change on a system-versioned table proceed |
| Lock and command timeouts | ✓ | ✓ | ✓ | ✓ | `Target:LockTimeoutSeconds`, `Target:ContentionRetryAttempts`, `Target:CommandTimeoutSeconds` |
| One deploy per target at a time | ✓ | ✓ | ✓ | ✓ | A second deploy of the same product to the same database fails at once and changes nothing; `--WhatIf` and `--Drift` take no lock |
| Expression change detection | ✓ | ✓ | ✓ | ✓ | Checks, defaults, computed columns and predicates are compared as declared, not as the engine rewrote them |
| Table ownership | ✓ | ✓ | ✓ | ✓ | Each product marks its tables; a table owned by another product is refused |
| Checkpoint and resume | ✓ | ✓ | ✓ | ✓ | `--ResumeQuench`, `--CheckpointDirectory` |
| ZIP packages | ✓ | ✓ | ✓ | ✓ | `SchemaPackagePath` may name a `.zip` |
| Helper objects in the target | ✓ | ✓ | ✓ | ✓ | `KindleTheForge` installs readable procedures and tracking tables: a `SchemaSmith` schema on SQL Server and PostgreSQL, a `SchemaSmith_` prefix on MySQL and MariaDB. `ForceReKindle`, `--SkipKindlingForge`; with kindling off, a run that uses the helpers refuses ones another version installed, before changing anything |
| Quench procedures callable from scripts | ✓ | ✓ | ✓ | ✓ | A migration script can call `TableQuench` and the other procedures directly |
| Legacy model encoding | ✓ | n/a | n/a | n/a | Below compatibility level 130 the model is passed as XML instead of JSON, automatically; `Target:CompatEncoding` overrides |

## SchemaQuench -- Data Delivery

Reference data delivered with the schema. Reference: [DataDelivery](end-user/reference/table-json.md#datadelivery), [Table Data Delivery](end-user/reference/schemaquench.md#table-data-delivery).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Declarative data delivery | ✓ | ✓ | ✓ | ✓ | `DataDelivery` on a table names a `ContentFile` and a `MergeType`. Version-gated on MySQL |
| Merge types | ✓ | ✓ | ✓ | ✓ | `Insert`, `Insert/Update`, `Insert/Update/Delete` |
| Match columns with NULL-safe keys | ✓ | ✓ | ✓ | ✓ | `MatchColumns`; a `*` prefix compares NULLs as equal |
| Row filter | ✓ | ✓ | ✓ | ✓ | `MergeFilter` scopes the rows considered, deletes included |
| Foreign-key-aware ordering | ✓ | ✓ | ✓ | ✓ | Two passes, so parents arrive before children without hand ordering |
| Multiple and conditional deliveries | ✓ | ✓ | ✓ | ✓ | An array of deliveries, each with `ShouldApplyExpression` and `VariantName` |
| JSON and XML content | ✓ | ✓ | ✓ | ✓ | `ContentEncoding`: Json or Xml |
| Disable triggers during delivery | ✓ | ✓ | n/a | n/a | `MergeDisableTriggers` |
| Disable rules during delivery | n/a | ✓ | n/a | n/a | `MergeDisableRules` |
| Descendant partition control | n/a | ✓ | n/a | n/a | `MergeUpdateDescendents` |
| Session time zone | n/a | n/a | ✓ | ✓ | `TimeZone`, so `TIMESTAMP` values arrive unchanged |
| Hand-written data scripts | ✓ | ✓ | ✓ | ✓ | `Table Data/` folder, in the TableData slot |

## SchemaQuench -- Safety and Drop Control

What a deploy may remove, and how it is stopped. Reference: [Configuration](end-user/reference/configuration.md#destructivechangepolicy), [Recyclebin](end-user/reference/recyclebin.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Destructive change policy | ✓ | ✓ | ✓ | ✓ | `Target:DestructiveChangePolicy`: `allow`, `warn` or `fail` for a dropped table or column; `Target:AcceptDestructive` names the intended ones |
| Drop cascade | ✓ | ✓ | ✓ | ✓ | Drop flags resolve across environment, product, template and table; a `false` at any level cannot be turned back on below it |
| Drop removed tables | ✓ | ✓ | ✓ | ✓ | `DropTablesRemovedFromProduct` |
| Drop removed columns | ✓ | ✓ | ✓ | ✓ | `DropColumnsRemovedFromProduct` |
| Drop removed indexes | ✓ | ✓ | ✓ | ✓ | `DropIndexesRemovedFromProduct`; `DropUnknownIndexes` for indexes never declared |
| Drop removed foreign keys | ✓ | ✓ | ✓ | ✓ | `DropForeignKeysRemovedFromProduct` |
| Drop removed check constraints | ✓ | ✓ | ✓ | ✓ | `DropCheckConstraintsRemovedFromProduct` |
| Drop removed exclusion constraints | n/a | ✓ | n/a | n/a | `DropExcludeConstraintsRemovedFromProduct` |
| Drop removed statistics | ✓ | ✓ | n/a | n/a | `DropStatisticsRemovedFromProduct` |
| Drop removed indexed and materialized views | ✓ | ✓ | n/a | n/a | `DropViewsRemovedFromProduct` |
| Drop removed events | n/a | n/a | ✓ | ✓ | `DropEventsRemovedFromProduct`; environment level only, off by default |
| Drop removed periods | n/a | n/a | n/a | ✓ | `DropPeriodsRemovedFromProduct`; off by default |
| Drop protection | ✓ | ✓ | ✓ | ✓ | `PreventDrop` on a table, or as a setting for the whole run |
| Recycle bin | ✓ | ✓ | ✓ | ✓ | Optional `CustomTableDrop` and `CustomTableRestore` hooks turn a table drop into a recoverable move |
| No transaction surprises | ✓ | ✓ | ✓ | ✓ | What a failed deploy leaves is documented per engine, and a re-run picks up where it stopped. See [Transactions and Atomicity](end-user/reference/schemaquench.md#transactions-and-atomicity) |

## SchemaQuench -- Pre-Flight, WhatIf and Drift

Read-only runs that answer a question before, or instead of, a deploy. Reference: [Validate](end-user/reference/validate.md), [Pre-Flight Diagnostics](end-user/reference/schemaquench.md#pre-flight-diagnostics), [WhatIf Mode](end-user/reference/schemaquench.md#whatif-mode), [Drift Checks](end-user/reference/schemaquench.md#drift-checks).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| `--Validate` | ✓ | ✓ | ✓ | ✓ | Checks a package from its files, with no connection |
| Validate: package load | ✓ | ✓ | ✓ | ✓ | A file or template that cannot load is a finding, not a crash |
| Validate: duplicates and cross-object coherence | ✓ | ✓ | ✓ | ✓ | Duplicate objects, foreign keys, indexes, partitioning, temporal and ledger columns, sequences, events and more, by engine; on PostgreSQL, two kinds of object that take one name (`SS-DUP-003`); elsewhere, names that differ only in case or accents (`SS-DUP-004`); two script files for one object (`SS-DUP-005`); tables or columns that take each other's names (`SS-REN-001`) |
| Validate: tokens | ✓ | ✓ | ✓ | ✓ | Undefined, unclosed and unused tokens, and file tokens whose file is missing; a bare `{{SchemaName}}` that names an object in a schema template (`SS-TOK-005`); an object token in a product-level script (`SS-TOK-009`); a token without a value in a `ShouldApplyExpression` (`SS-TOK-010`) |
| Validate: schema-template tenant references | ✓ | ✓ | n/a | n/a | A key or type that names one of the template's own tenants, when the `SchemaIdentificationScript` selects it as a string literal (`SS-TEN-001`) |
| Validate: JSON schema and staleness | ✓ | ✓ | ✓ | ✓ | Every JSON file against its schema; a misnamed property is an error |
| Validate: settings files | ✓ | ✓ | ✓ | ✓ | `ServerSettings.json` and `DatabaseSettings.json` |
| Validate: file names and deprecated aliases | ✓ | ✓ | ✓ | ✓ | Warnings |
| `--TestConnection` | ✓ | ✓ | ✓ | ✓ | Connects to every configured server and checks `MinimumVersion` |
| `--PreviewTargets` | ✓ | ✓ | ✓ | ✓ | Lists the databases and schemas each template would deploy to |
| `--WhatIf` | ✓ | ✓ | ✓ | ✓ | Reports what a deploy would change and changes nothing of yours; `--WhatIfDetail` sets console detail |
| `--Drift` | ✓ | ✓ | ✓ | ✓ | Reports whether a deploy would change anything; exit code `5` on drift. On MySQL and MariaDB with kindling on it needs `Target:DriftHelperDatabase` |
| `--Tables` / `Target:Tables` | ✓ | ✓ | ✓ | ✓ | `--Drift` or `--WhatIf` checks only the named tables; the summary records the scope (`run.tableScope`) |
| `--DriftFailOn:<list>` | ✓ | ✓ | ✓ | ✓ | With `--Drift`, narrows which actions and object types count as drift |
| Drift grouped by plan | ✓ | ✓ | ✓ | ✓ | Targets that need the same change are reported once |

## Server and Database Settings

A package can say how its servers and databases should be configured; SchemaQuench fixes or reports each setting. Reference: [Server and Database Settings](end-user/reference/schema-packages.md#server-and-database-settings), [Server Settings guide](end-user/guide/13-server-settings.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Server settings | ✓ | ✓ | ✓ | ✓ | `ServerSettings.json`. SQL Server `Configuration` and `TraceFlag`; PostgreSQL `Parameter`; MySQL and MariaDB `Variable` |
| Database settings | ✓ | ✓ | ✓ | ✓ | `DatabaseSettings.json`. SQL Server `Option` and `ScopedConfiguration` (version-gated); PostgreSQL `Parameter`; MySQL and MariaDB `Option` (character set, collation) |
| Fix or report, per setting | ✓ | ✓ | ✓ | ✓ | `Fix` and `OnDrift` (Warn, Error, Ignore) are required on every setting |
| Per-class variants | ✓ | ✓ | ✓ | ✓ | `ShouldApplyExpression` and `VariantName` on a setting |
| Spelling-insensitive comparison | ✓ | ✓ | ✓ | ✓ | `ON` and `1`, units and keyword case compare as the engine compares them |
| Restart-pending detection | ✓ | ✓ | ✓ | ✗ | A fix that waits for a restart is reported. MySQL from 8.0; MariaDB cannot say |
| Persisted across restarts | ✓ | ✓ | ✓ | ✗ | MySQL from 8.0 (`SET PERSIST`). On MariaDB, and for a SQL Server trace flag, the fix is reapplied by the next deploy after a restart |
| Out-of-range values not sent | ✓ | ✓ | ✓ | ✓ | A value the target's version does not take is reported, not applied |
| Applied to secondary servers | ✓ | n/a | n/a | n/a | Server settings run on each configured server |
| Captured by SchemaTongs | ✓ | ✓ | ✓ | ✓ | `ShouldCast:ServerSettings`, `ShouldCast:DatabaseSettings`, with a default policy, an allowlist, and JSON or script output |

## SchemaQuench -- Records and Reporting

What a deploy leaves behind for people and pipelines. Reference: [Deployment Summary Report](end-user/reference/deployment-summary-report.md), [Deployment Record](end-user/reference/schemaquench.md#deployment-record), [Configuration -- Logging](end-user/reference/configuration.md#logging).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Deployment summary | ✓ | ✓ | ✓ | ✓ | `Summary.json` and `Summary.md` on every exit path; `--report` moves them |
| Summary JSON schema | ✓ | ✓ | ✓ | ✓ | `--WriteSummarySchema` writes the schema of this version's `Summary.json` |
| Object changes, timing and bottlenecks | ✓ | ✓ | ✓ | ✓ | What changed per target, each object counted once, scripts named by their path in the package; slot timings, lock waits; `BottleneckThresholdMs` |
| Downgrade list | ✓ | ✓ | ✓ | ✓ | Each feature a target could not take, and the target it was downgraded on |
| Engine per target | ✓ | ✓ | ✓ | ✓ | Each target's engine version, the number versions are compared with, its edition and, on SQL Server, the compatibility level; one `Engine:` line per distinct engine in `Summary.md` |
| Destructive change list | ✓ | ✓ | ✓ | ✓ | Each dropped table or column, with its row count |
| Run identity | ✓ | ✓ | ✓ | ✓ | Commit, branch, pipeline and actor, read from GitHub Actions, Azure DevOps, GitLab and Jenkins, or set with the `Run…` settings |
| Deployment history record | ✓ | ✓ | ✓ | ✓ | A `DeploymentHistory` row per template per database, or per schema: when, from what release, by whom, and how it ended, and the engine's version, edition and compatibility level. `DeploymentHistory`, `DeploymentHistoryRetentionDays` |
| Failure roll-up | ✓ | ✓ | ✓ | ✓ | `SchemaQuench - Failures.log` groups failures by target; `FailureContextLines` |
| Debug SQL files | ✓ | ✓ | ✓ | ✓ | `--WriteDebugSql` writes the resolved SQL of each step to `ArtifactPath` |
| Script output in the log | ✓ | ✓ | n/a | n/a | `VerboseLogging` adds `PRINT` and `RAISE NOTICE` output from your scripts |

## SchemaTongs -- Extraction

Reads a live database into a schema package with plain catalog queries. Reference: [SchemaTongs](end-user/reference/schematongs.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Package initialization | ✓ | ✓ | ✓ | ✓ | Writes `Product.json`, `Template.json` and the folder layout |
| Per-object-type toggles | ✓ | ✓ | ✓ | ✓ | `ShouldCast` flags; a flag that does not apply to the engine is ignored |
| Object list filter | ✓ | ✓ | ✓ | ✓ | `ShouldCast:ObjectList` extracts named objects only |
| Editor JSON schemas | ✓ | ✓ | ✓ | ✓ | `.json-schemas/` generated from the current model, and a `$schema` key in each package file |
| `--WriteSchemasOnly` | ✓ | ✓ | ✓ | ✓ | Regenerates the schemas with no database connection |
| Orphan detection | ✓ | ✓ | ✓ | ✓ | `OrphanHandling:Mode`: Detect, DetectWithCleanupScripts, DetectDeleteAndCleanup |
| Script validation | ✓ | ✓ | ✓ | ✓ | `ShouldCast:ValidateScripts`; failures saved as `.sqlerror` files. Triggers are not validated on MySQL and MariaDB |
| Folder mapping | ✓ | ✓ | ✓ | ✓ | `FolderMapping` renames the default folders |
| Subfolder preservation | ✓ | ✓ | ✓ | ✓ | A file you moved into a subfolder stays there on re-extraction |
| Custom property preservation | ✓ | ✓ | ✓ | ✓ | `Extensions` survive re-extraction |
| Variant reconciliation | ✓ | ✓ | ✓ | ✓ | Conditional variants in the package are kept on re-extraction |
| Column and object order | ✓ | ✓ | ✓ | ✓ | `Product:PreserveExistingOrder`, `Product:ObjectOrder` |
| Check constraint style | ✓ | ✓ | n/a | n/a | `Product:CheckConstraintStyle` |
| Schema-template extraction | ✓ | ✓ | n/a | n/a | `Source:Schema` extracts one schema as a template, with references rewritten to the quoted token (`[{{SchemaName}}]`, `"{{SchemaName}}"`), so a tenant whose name needs quoting deploys |
| Server and database settings capture | ✓ | ✓ | ✓ | ✓ | See Server and Database Settings |
| Server objects capture | ✓ | n/a | n/a | n/a | `ShouldCast:ServerObjects` |
| Prerequisite scripts | ✓ | n/a | n/a | n/a | Always Encrypted keys and partition functions and schemes are written to `Prerequisites/` |
| Version pre-flight | ✓ | ✓ | ✓ | ✓ | The source version is logged and a below-floor server refused |
| Read-only replica extraction | ✓ | ✓ | ✓ | ✓ | Against a read-only source the helpers are verified instead of installed |
| System and SchemaSmith objects excluded | ✓ | ✓ | ✓ | ✓ | System schemas, extension members (PostgreSQL) and SchemaSmith's own objects are left out. See [Excluded Objects](end-user/reference/schematongs.md#excluded-objects) |
| Encrypted modules skipped with a warning | ✓ | n/a | n/a | n/a | An encrypted module has no readable definition |
| Unsafe file-name characters encoded | ✓ | ✓ | ✓ | ✓ | Percent-encoding for characters a file name cannot hold |
| Exit code reports what was left out | ✓ | ✓ | ✓ | ✓ | `1` when an object was skipped, `2` when a table failed |

## DataTongs -- Data Extraction

Extracts table data as content files for declarative delivery and as merge scripts. Reference: [DataTongs](end-user/reference/datatongs.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Content files | ✓ | ✓ | ✓ | ✓ | `.tabledata` files, read by `DataDelivery`; `ShouldCast:OutputContentFiles` |
| Merge scripts | ✓ | ✓ | ✓ | ✓ | `ShouldCast:OutputScripts`. SQL Server `MERGE`; PostgreSQL `MERGE` or `UPDATE` and `INSERT` by source version; MySQL and MariaDB `UPDATE` and `INSERT`. Version-gated on MySQL |
| Key detection | ✓ | ✓ | ✓ | ✓ | The primary key, or on SQL Server and PostgreSQL a whole-table unique index, when `KeyColumns` is blank |
| NULL-safe key match | ✓ | ✓ | ✓ | ✓ | `*` prefix on a key column |
| Row filter | ✓ | ✓ | ✓ | ✓ | `Filter` on a table |
| Column subset | ✓ | ✓ | ✓ | ✓ | `SelectColumns` |
| Update and delete branches | ✓ | ✓ | ✓ | ✓ | `ShouldCast:MergeUpdate`, `ShouldCast:MergeDelete`; `MergeType` per table |
| `--ConfigureDataDelivery` | ✓ | ✓ | ✓ | ✓ | Writes the `DataDelivery` block into each table's JSON; `--TemplatePath` |
| Tokenized scripts | ✓ | ✓ | ✓ | ✓ | `ShouldCast:TokenizeScripts` puts the rows behind a content-file token |
| Delivery encoding | ✓ | ✓ | ✓ | ✓ | `--DeliveryEncoding`: Json or Xml. Xml is the default from an older SQL Server source |
| Schema-template data extraction | ✓ | ✓ | n/a | n/a | `Source:Schema`; scripts use `{{SchemaName}}` |
| Trigger disable wrapping | ✓ | ✓ | n/a | n/a | `ShouldCast:DisableTriggers` |
| Rule disable wrapping | n/a | ✓ | n/a | n/a | `ShouldCast:DisableRules` |
| Descendant control | n/a | ✓ | n/a | n/a | `ShouldCast:UpdateDescendents` |
| Identity and auto-increment values kept | ✓ | ✓ | ✓ | ✓ | `IDENTITY_INSERT`, `OVERRIDING SYSTEM VALUE`, explicit values on insert |
| Computed and generated columns left out | ✓ | ✓ | ✓ | ✓ | |
| Spatial values | ✓ | ✓ | ✓ | ✓ | Text form with the SRID; PostGIS on PostgreSQL |
| Vector values | ✓ | ✓ | ✓ | ✓ | Carried exactly, on servers that have a vector type (pgvector on PostgreSQL) |
| JSON and array values | n/a | ✓ | n/a | n/a | `json`, `jsonb` and arrays round-trip |
| HierarchyID, XML and legacy large-object types | ✓ | n/a | n/a | n/a | |
| Memory-optimized, ledger and graph node tables | ✓ | n/a | n/a | n/a | Delivered with the statements each table type accepts |
| Undeliverable types reported | ✓ | ✓ | ✓ | ✓ | A column whose type cannot round-trip is left out with a warning, and the run exits `1` |
| Deterministic output | ✓ | ✓ | ✓ | ✓ | Rows are ordered by key, so an unchanged source produces identical files |

## SchemaShears -- Patch Packages

Builds a stand-alone patch package from a list of changed files. Reference: [SchemaShears](end-user/reference/schemashears.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Manifest-driven patch | ✓ | ✓ | ✓ | ✓ | `--Manifest` lists product-relative paths; `git diff --name-only` produces one |
| Always-include file | ✓ | ✓ | ✓ | ✓ | `--AlwaysInclude` names files and folders every patch carries |
| Scaffolding added automatically | ✓ | ✓ | ✓ | ✓ | `Product.json` and the `Template.json` of each template the patch touches |
| Drop suppression | ✓ | ✓ | ✓ | ✓ | The patch turns every drop category off, so a subset keeps what it leaves out; indexed and materialized views go in all together or not at all |
| Selective drops | ✓ | ✓ | ✓ | ✓ | `--AllowDrops` re-enables named categories |
| Migration tracking kept | ✓ | ✓ | ✓ | ✓ | A patch never prunes the run-once record of scripts it does not carry |
| ZIP output | ✓ | ✓ | ✓ | ✓ | `--Zip` |

## Token System

Tokens are resolved in every script and every SQL-valued JSON field before it runs. Reference: [Script Tokens](end-user/reference/script-tokens.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| `{{TokenName}}` replacement | ✓ | ✓ | ✓ | ✓ | In scripts and JSON expression fields |
| Product and template tokens | ✓ | ✓ | ✓ | ✓ | `ScriptTokens` in `Product.json`; a template's override the product's |
| Settings and environment overrides | ✓ | ✓ | ✓ | ✓ | `ScriptTokens` in the settings file, or `SmithySettings_ScriptTokens__<Name>` |
| `{{ProductName}}`, `{{TemplateName}}` | ✓ | ✓ | ✓ | ✓ | Automatic |
| `{{SchemaName}}` | ✓ | ✓ | n/a | n/a | The current schema in a schema template |
| `{{ServerMajorVersion}}`, `{{CompatibilityLevel}}` | ✓ | ✓ | ✓ | ✓ | The detected target version, for version-gated scripts and expressions |
| `{{TableSchema}}` | ✓ | ✓ | ✓ | ✓ | The template's tables as JSON |
| `{{IndexedViewSchema}}` | ✓ | n/a | n/a | n/a | |
| `{{MaterializedViewSchema}}` | n/a | ✓ | n/a | n/a | |
| `{{SequenceSchema}}` | ✓ | ✓ | n/a | ✓ | Declared sequences as JSON |
| `{{DomainTypeSchema}}`, `{{EnumTypeSchema}}` | n/a | ✓ | n/a | n/a | |
| `{{EventSchema}}` | n/a | n/a | ✓ | ✓ | |
| XML twins of the model tokens | ✓ | ✓ | ✓ | ✓ | `{{TableXml}}` and friends, for a SQL Server database below compatibility level 130 |
| Cross-template tokens | ✓ | ✓ | ✓ | ✓ | `{{TableSchema_<TemplateName>}}`, `{{ObjectScripts_<TemplateName>}}`, `{{QueryTokens_<TemplateName>}}` |
| Custom property tokens | ✓ | ✓ | ✓ | ✓ | Values from `Extensions` |
| `<*File*>` | ✓ | ✓ | ✓ | ✓ | A token whose value is a file's text |
| `<*BinaryFile*>` | ✓ | ✓ | ✓ | ✓ | A file as the engine's binary literal |
| `<*Query*>`, `<*QueryFile*>` | ✓ | ✓ | ✓ | ✓ | A token whose value is a query result from the target |
| `<*SpecificTable*>` | ✓ | ✓ | ✓ | ✓ | One table's JSON; `<*SpecificTableXml*>` for XML |
| `<*SpecificIndexedView*>` | ✓ | n/a | n/a | n/a | |
| `<*SpecificMaterializedView*>` | n/a | ✓ | n/a | n/a | |
| Sensitive values masked in logs | ✓ | ✓ | ✓ | ✓ | Token and setting values with sensitive names, connection-string passwords and URL credentials; `LogHygiene` tunes it |

## Configuration & CLI

Each tool reads a settings file, environment variables and command-line switches, in that order of precedence. The columns in this table are the tools. Reference: [Configuration](end-user/reference/configuration.md).

| Feature | SchemaQuench | SchemaTongs | DataTongs | SchemaShears | Notes |
|---|:---:|:---:|:---:|:---:|---|
| Settings file | ✓ | ✓ | ✓ | ✓ | `<Tool>.settings.json`, found in the working directory or beside the executable |
| Environment variable overrides | ✓ | ✓ | ✓ | ✓ | `SmithySettings_` prefix, `__` between levels |
| Any setting as a switch | ✓ | ✓ | ✓ | ✓ | `--<Key>=<value>` |
| Unknown arguments refused | ✓ | ✓ | ✓ | ✓ | A misspelled switch stops the run before anything connects |
| Unknown settings reported | ✓ | ✓ | ✓ | ✓ | An unrecognized settings key is a warning |
| Switch styles | ✓ | ✓ | ✓ | ✓ | `--`, `-` or `/` prefix; `:` or `=` before the value; names are case-insensitive |
| `--version`, `--help` | ✓ | ✓ | ✓ | ✓ | |
| First-run screen | ✓ | ✓ | ✓ | ✓ | Run with no arguments and no settings, a tool names the settings to fill in |
| `--ConfigFile` | ✓ | ✓ | ✓ | ✓ | |
| `--LogPath` | ✓ | ✓ | ✓ | ✓ | |
| `--ConnectionString` | ✓ | ✓ | ✓ | n/a | Replaces the individual connection settings |
| `--Encrypt`, `--NoEncrypt` | ✓ | ✓ | ✓ | n/a | Sets transport encryption with the right property for the engine |
| Connection settings | ✓ | ✓ | ✓ | n/a | `Server`, `Port`, `User`, `Password`, `ConnectionProperties`; DataTongs and SchemaTongs `Source` keys fall back to `Target` |
| Windows authentication | ✓ | ✓ | ✓ | n/a | SQL Server only; `IntegratedSecurity`, or a blank user |
| `--ExitNonZeroOnWarning` | ✓ | ✓ | ✓ | ✓ | Exit `1` when the run logged a warning |
| `--ExitZeroOnDowngrade` | ✓ | n/a | n/a | n/a | Exit `0` when the only shortfall was a downgraded feature |
| Exit codes `0`--`5` | ✓ | ✓ | ✓ | ✓ | `0` done; `1` finished but not everything was produced; `2` failed for a reason you can fix; `3` unexpected error; `4` log backup failed; `5` drift found (SchemaQuench `--Drift`) |
| `--Validate`, `--TestConnection`, `--PreviewTargets`, `--WhatIf`, `--WhatIfDetail`, `--Drift`, `--DriftFailOn` | ✓ | n/a | n/a | n/a | See Pre-Flight, WhatIf and Drift |
| `--ResumeQuench`, `--CheckpointDirectory` | ✓ | n/a | n/a | n/a | |
| `--report`, `--WriteSummarySchema`, `--WriteDebugSql`, `--verbose` | ✓ | n/a | n/a | n/a | |
| `--ForceReKindle`, `--SkipKindlingForge` | ✓ | n/a | n/a | n/a | |
| `--WriteSchemasOnly` | n/a | ✓ | n/a | n/a | |
| `--ConfigureDataDelivery`, `--TemplatePath`, `--DeliveryEncoding` | n/a | n/a | ✓ | n/a | |
| `--Source`, `--Manifest`, `--AlwaysInclude`, `--Output`, `--Zip`, `--AllowDrops` | n/a | n/a | n/a | ✓ | |
| Progress and error logs | ✓ | ✓ | ✓ | ✓ | `<Tool> - Progress.log`, `<Tool> - Errors.log`; the console mirrors the progress log, colored by level |
| Structured logs | ✓ | ✓ | ✓ | ✓ | `LogFormat: json` writes one JSON object per line, with the run id and target fields |
| Log backup per run | ✓ | ✓ | ✓ | ✓ | Each run's logs are copied to a numbered `<Tool>.NNNN` folder |
| Startup configuration in the log | ✓ | ✓ | ✓ | ✓ | With sensitive values masked |

## Distribution & Install

How the tools reach your machine. Every channel except the Docker image installs all four tools. Reference: [Installation](end-user/guide/installation.md).

| Channel | Windows | Linux | macOS | Notes |
|---|:---:|:---:|:---:|---|
| winget | ✓ | n/a | n/a | `winget install SchemaSmith.SchemaSmith`; x64 |
| Chocolatey | ✓ | n/a | n/a | `choco install schemasmith` |
| `.deb` package | n/a | ✓ | n/a | Debian and Ubuntu; amd64 and arm64 |
| `.rpm` package | n/a | ✓ | n/a | RHEL, Fedora, Amazon Linux; x86_64 and aarch64 |
| AUR | n/a | ✓ | n/a | Arch Linux; `schemasmith-bin` |
| `install.sh` | n/a | ✓ | ✓ | POSIX `sh`; detects OS and architecture and verifies SHA-256. `INSTALL_VERSION`, `INSTALL_DIR` |
| Docker image | n/a | ✓ | n/a | SchemaQuench only; `linux/amd64` and `linux/arm64`, on Docker Hub and GHCR |
| Release `.zip` archive | ✓ | n/a | n/a | win-x64, win-arm64 |
| Release `.tar.gz` archive | n/a | ✓ | ✓ | linux-x64, linux-arm64, osx-x64, osx-arm64 |
| Self-contained executables | ✓ | ✓ | ✓ | No .NET runtime to install |
| Bundled ICU | n/a | ✓ | n/a | No system ICU package needed, so the tools run on minimal images |
| `/usr/bin` symlinks | n/a | ✓ | n/a | `.deb` and `.rpm`; binaries under `/usr/lib/schemasmith/` |
| `SHA256SUMS` manifest | ✓ | ✓ | ✓ | One file per release covers every artifact |
| Authenticode signing | ✓ | n/a | n/a | Every `.exe` is signed, x64 and ARM64 |
| Build provenance attestation | ✓ | ✓ | ✓ | `gh attestation verify` on every `.zip`, `.tar.gz`, `.deb` and `.rpm` |
| CycloneDX SBOM | ✓ | ✓ | ✓ | Published with each release |

## Automation & Integrations

Running SchemaSmith from a pipeline or an assistant. Reference: [CI/CD Integration](end-user/guide/07-cicd-integration.md), [Using SchemaSmith with Claude Code](end-user/guide/claude-code.md).

| Feature | SQL Server | PostgreSQL | MySQL | MariaDB | Notes |
|---|:---:|:---:|:---:|:---:|---|
| GitHub Action | ✓ | ✓ | ✓ | ✓ | SchemaSmith Deploy runs SchemaQuench in a workflow. Modes: `deploy`, `whatif`, `drift`, `validate`, `test-connection`, `preview-targets` |
| Job summary and pull request comment | ✓ | ✓ | ✓ | ✓ | The action writes the run's summary to the job page and, on request, to a pull request comment it updates |
| Action outputs | ✓ | ✓ | ✓ | ✓ | `exit-code`, `log-dir`, `summary-path`, `summary-json-path` |
| Any CI system | ✓ | ✓ | ✓ | ✓ | Plain executables, configured by environment variables; examples for GitHub Actions, Jenkins, GitLab CI and Azure DevOps |
| Claude Code plugin | ✓ | ✓ | ✓ | ✓ | Runs and reads the tools from a conversation: install, connect, extract, preview, deploy, drift, explain-run, ci. It does not edit packages, and deploys only after you confirm the target |
