# Declared Objects Reference

Tables are not the only objects a package can declare. Sequences, PostgreSQL domain and enum types, MySQL and MariaDB scheduled events, SQL Server indexed views and PostgreSQL materialized views each have a JSON form that SchemaQuench compares with the database on every deploy and converges when it differs, as it does a table. This page is the reference for each of those formats, and for when to declare an object rather than script it.

Table files are in the [Table JSON Reference](table-json.md); the package layout around both is in the [Schema Packages Reference](schema-packages.md).

---

## Declared and Scripted Objects

Four object types accept two authoring forms, and choosing between them is the same decision every time. A
**declared** object is a `.json` file: SchemaSmith compares it against the database on each deploy, converges
it when it differs, and leaves it in place when it leaves the package (scheduled events are the exception: see
the table below). A **scripted** object is a `.sql` file in
the same folder: it is never compared with a declaration and never removed by absence, and it runs on every deploy -- except a scripted event, which runs again only when its text or the event on the server has changed (see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts)). Both forms are
supported, both can live in one package, and existing scripted packages need no change.

| Object type | Folder | Engine |
|---|---|---|
| Sequences | `Sequences/` | PostgreSQL / SQL Server / MariaDB |
| Domain types | `Domain Types/` | PostgreSQL |
| Enum types | `Enum Types/` | PostgreSQL |
| Scheduled events | `Events/` | MySQL / MariaDB |

> **Why the declared form exists.** None of these objects has a `CREATE OR REPLACE`, so the scripted form is
> always a *guarded* `CREATE` — and a guard only helps the first time. Once the object exists the guard
> skips, so editing the value list, the `CHECK`, or the event body in the `.sql` changes nothing on every
> later deploy, while the run still reports success. That is the failure the declared form removes: it is not
> a matter of taste, it is the difference between an edit that lands and one that silently does not.

**Declaring the same object both ways is a conflict**, because the scripted form re-runs and undoes what the
declared form just converged. Where SchemaSmith can detect it, [`--Validate`](validate.md) reports it — for
scheduled events, as `SS-EVT-001`.

### Where convergence stops

Every declared type draws a boundary, and it is drawn in the same place for the same reason: SchemaSmith
converges the object's *definition*, and refuses where converging would destroy data or is impossible in the
engine. Each is documented in full in its own section below.

| Object | Converged | Where it stops, and why |
|---|---|---|
| Sequence | type, increment, bounds, cache | **The current position is never managed** — it records which numbers were handed out, so it is data, not schema. On SQL Server the type and the start cannot be altered: a changed type, or a range that leaves out the start or current value, is refused, and `Start` applies at creation |
| Domain type | `CHECK`, default, nullability | **A base-type or collation change is refused** — PostgreSQL has no `ALTER DOMAIN … TYPE` or `… COLLATE`; it is a syntax error, not an unsupported operation |
| Enum type | added values, ordering | **Removing a value is reported, never performed** — PostgreSQL cannot remove one without recreating the type, which would drop every column using it |
| Scheduled event | schedule, body, status | **Removal reaches only events SchemaSmith created**, and only with `DropEventsRemovedFromProduct` on — one made by hand is never touched |

## Sequence JSON Format (PostgreSQL, SQL Server, MariaDB)

Sequences live in the `Sequences/` directory of each template, which accepts both `.json` (declared and converged) and `.sql` (scripted, exactly as before). The PostgreSQL form is below; MariaDB's differences follow it.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Sequence name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `DataType` | string | `"bigint"` | `smallint`, `integer` or `bigint`. |
| `Start` | long | `null` | The value the sequence starts from **when it is created**. This is not the current value — see below. |
| `Increment` | long | `1` | Step between values. Negative for a descending sequence. |
| `MinValue` | long | `null` | Omit for the type's natural minimum. |
| `MaxValue` | long | `null` | Omit for the type's natural maximum. |
| `Cache` | long | `1` | Values pre-allocated per session. Higher is faster but leaves larger gaps after a crash. |
| `Cycle` | bool | `false` | Wrap to `MinValue` after `MaxValue` instead of erroring. |
| `Description` | string | `null` | `COMMENT ON SEQUENCE` on PostgreSQL; the sequence's `COMMENT` on MariaDB. Omitted, an existing comment is left alone; `""` removes it. See [Descriptions](table-json.md#descriptions). |
| `PersistenceType` | string | `null` | **PostgreSQL 15+.** `Unlogged` for a sequence that skips the write-ahead log, or `Logged`. Left out, a new sequence is created logged and an existing one's persistence is not changed. Below 15 the clause is dropped under the [unsupported-feature policy](engine-compatibility.md#version-adaptive-code-generation). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: a sequence whose predicate is false on the target is left out of that deploy. See [Conditional Application](schema-packages.md#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**The current value is never managed.** A sequence's position records which numbers have already been handed out, so it is data rather than schema. If a deploy reset it, the next insert would re-issue keys already in use. `Start` only applies when the sequence is created; SchemaSmith never issues `RESTART`, and extraction never captures the current value.

**Sequences the engine owns are not managed here.** A `serial` or `IDENTITY` column generates its own sequence, which belongs to that column's declaration; those are excluded from extraction.

```json
{
  "Name": "invoice_number_seq",
  "Schema": "public",
  "DataType": "bigint",
  "Start": 1000,
  "Increment": 1,
  "Cache": 1,
  "Cycle": false
}
```

**MariaDB** (10.3 and later; MySQL has no sequence at any version) reads two sequence names as one only where the server does: case counts when `lower_case_table_names` is `0`, and accents always count. Two declarations that apply to one sequence stop the deploy before any sequence is changed. It declares the same properties with these differences: there is no `Schema`, because a MariaDB schema is the database; `DataType` is an integer type (`tinyint`, `smallint`, `mediumint`, `int` or `bigint`, optionally `unsigned`; `integer` is accepted as a spelling of `int`) and needs MariaDB 11.5, below which every sequence is a signed `bigint` and another type is recorded as a downgrade; `Cache` defaults to `1000`, as it does in MariaDB; and an omitted `Start`, `MinValue` or `MaxValue` is left to the engine at creation and never compared afterwards. `ShouldApplyExpression`, `VariantName`, `Description` and `Extensions` work as they do on PostgreSQL; changing the `Description` of an existing sequence, like any change to it, discards the values its sessions have cached, so the next value skips ahead. Lowering `MaxValue` below the position a running sequence has already reserved (its cache, 1000 values by default) is the one attribute change the engine does not take quietly: a cycling sequence wraps to `MinValue` on its next value and a non-cycling one errors, which is MariaDB's rule rather than SchemaSmith's. A column that defaults to a sequence is declared with the bare name, `nextval(`invoice_number_seq`)`, which is how SchemaTongs writes it: the catalog qualifies it with the database, and a package has to deploy to any database.

**SQL Server** (2012 and later) declares the same properties with these differences. `Schema` defaults to `dbo`.
`DataType` is `tinyint`, `smallint`, `int`, `bigint`, or `decimal(p)` / `numeric(p)` with up to 38 digits; a
user-defined alias type is accepted and compared as its base type, which is what SQL Server records for a sequence,
so extraction writes the base type. `Start`, `MinValue` and `MaxValue` take any whole number the type holds, 38 digits
included. An omitted `MinValue` or `MaxValue` is the type's bound, an omitted `Cache` is SQL Server's default cache,
and `0` means `NO CACHE`; each is converged back to that. `Description` is the `MS_Description` extended property.
Two attributes cannot be changed after creation, because `ALTER SEQUENCE` has no `AS` and no `START WITH`: a changed
`DataType` is refused, naming the sequence, and a different `Start` is reported and left as it is. SQL Server also
keeps a sequence's start value inside its range for life, so a `MinValue` above the start, or a range that leaves out
the current value, is refused before anything is altered; change such a sequence with a migration script. Below SQL
Server 2012 a declared sequence is skipped under the unsupported-feature policy.

```json
{
  "Schema": "billing",
  "Name": "InvoiceNumbers",
  "DataType": "decimal(18)",
  "Start": 100000,
  "Increment": 1,
  "Cache": 50
}
```

```json
{
  "Name": "invoice_number_seq",
  "Start": 1000,
  "Increment": 1,
  "Cache": 1000,
  "Cycle": false
}
```

---

## Domain Type JSON Format (PostgreSQL)

Domain types live in the `Domain Types/` directory of each template, which accepts **both** forms — `.json` (declared and converged) and `.sql` (scripted, exactly as before).

**Declaring a domain fixes a real trap.** There is no `CREATE OR REPLACE DOMAIN`, so a scripted domain is a guarded `CREATE DOMAIN` — and once the domain exists that guard skips. Editing the `CHECK` in the `.sql` file changes nothing at all, on every deploy, forever, and the run reports success. A declared domain is compared against the server and converged.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Domain name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `DataType` | string | | The underlying type, with its modifier where it has one — `integer`, `character varying(20)`, `numeric(10,2)`. Required. **Create-time only** — see below. |
| `NotNull` | bool | `false` | Converges in place via `ALTER DOMAIN … SET/DROP NOT NULL`. |
| `Default` | string | `null` | Default applied to a column of this domain that declares no default of its own. Converges in place. |
| `CheckConstraints` | array | `[]` | Named `CHECK` constraints — `{ "Name": "...", "Expression": "VALUE > 0" }`. Write the predicate alone, without the surrounding `CHECK (…)`. `"Validated": false` adds the constraint `NOT VALID`, so the values already stored in the domain's columns are not checked; `true` over such a constraint validates it and the deploy fails if any value violates it. Omitted, a new constraint is validated and an existing one is left as it is. Each entry may carry its own `Extensions`. |
| `Collation` | string | `null` | The domain's collation when it differs from the base type's, such as `"C"`; one in another schema is written delimited, as `"sales"."ci"`. Create-time only: PostgreSQL cannot alter it, so a change is refused rather than attempted. Leave it out and it is not checked. |
| `Description` | string | `null` | `COMMENT ON DOMAIN`. See [Descriptions](table-json.md#descriptions). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: a domain whose predicate is false on the target is left out of that deploy. See [Conditional Application](schema-packages.md#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**Constraints converge as a set.** One the package declares and the server lacks is added; one the server has and the package no longer declares is dropped. Dropping is safe here in a way removing an enum value is not — it removes a validation rule, destroys no data, and cascades to nothing.

**Adding a constraint validates the data already there** and fails if any existing row violates it, naming the offending column. That is PostgreSQL protecting you, and SchemaSmith does not work around it.

**A base-type change is refused, not applied.** PostgreSQL has no `ALTER DOMAIN … TYPE` — it is a syntax error, not an unsupported operation — so the only way to deliver one is to drop the domain, which drops every column typed by it. SchemaSmith names both the declared and the deployed type and stops. Change it with a migration script.

**Name your constraints.** PostgreSQL generates a name (`<domain>_check`, then `_check1`, …) when one is declared without it, and the name is the identity used for comparison. Extraction always emits a name.

```json
{
  "Name": "positive_amount",
  "Schema": "public",
  "DataType": "numeric(10,2)",
  "NotNull": true,
  "Default": "0",
  "CheckConstraints": [
    { "Name": "positive_amount_nonneg", "Expression": "VALUE >= 0" }
  ]
}
```

---

## Enum Type JSON Format (PostgreSQL)

Enum types live in the `Enum Types/` directory of each template, which accepts **both** forms — `.json` (declared and converged) and `.sql` (scripted, exactly as before).

**Declaring an enum fixes a real trap.** A scripted enum is created by a guarded `CREATE TYPE`; once the type exists that guard skips, so editing the value list in the `.sql` file does nothing at all — silently, and on every future deploy. A declared enum has its value list compared, and missing values are added.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Type name. Required. |
| `Schema` | string | `"public"` | Schema name. |
| `Values` | array of string | | The labels, **in order**. Required. |
| `Description` | string | `null` | `COMMENT ON TYPE`. See [Descriptions](table-json.md#descriptions). |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: an enum whose predicate is false on the target is left out of that deploy. See [Conditional Application](schema-packages.md#conditional-application). |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

**Order matters.** PostgreSQL sorts and compares enum values by declared position, not alphabetically, so a value you add in the middle of the list is added in the middle of the type — not appended.

**Removing a value is reported, not performed.** PostgreSQL cannot remove or reorder an enum value without recreating the type, which would mean dropping every column that uses it. A value the package no longer lists is left in place and named in the deploy log and the change manifest, so the divergence is visible rather than silent.

```json
{
  "Name": "order_status",
  "Schema": "public",
  "Values": [ "draft", "submitted", "shipped", "cancelled" ]
}
```

---

## Scheduled Event JSON Format (MySQL / MariaDB)

Scheduled events live in the `Events/` directory of each template. That folder accepts **both** forms:

- **`.json`** — declared. The event is compared against the server, converges when it differs, and can be removed when it leaves the package.
- **`.sql`** — scripted, exactly as before: never compared with a declaration, never removed by absence. It runs again whenever its text or the event on the server has changed since it last applied, and is skipped otherwise (see [Unchanged Object Scripts](schemaquench.md#unchanged-object-scripts)).

Existing packages need no change. Declaring the same event both ways is reported as `SS-EVT-001`.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | Event name. Required. |
| `Definition` | string | | The body after `DO`. A multi-statement body must be wrapped in `BEGIN … END` exactly as it would be in hand-written DDL. Required. |
| `ScheduleType` | string | `"EVERY"` | `"EVERY"` for a recurring event or `"AT"` for a one-shot. Read case-insensitively with surrounding spaces ignored; any other value stops the deploy rather than being guessed, since guessing would mean a one-shot event running on a schedule. |
| `Interval` | string | `null` | For `EVERY`: the interval as a value and a unit, e.g. `"1 DAY"` or `"30 MINUTE"`. Left out, `1 DAY`. Compared case- and spacing-insensitively. |
| `ExecuteAt` | string | `null` | For `AT`: when the event runs, once. |
| `Starts` | string | `null` | Optional start of the recurrence window. **Omit it and the server's own start time is left alone.** MySQL fills in an unspecified `STARTS` with the moment the event was created, so treating that as declared would make every later deploy see a difference and recreate the event — resetting its schedule each time. Set this only if you want a fixed start. SchemaTongs writes it only when the event was created with one. |
| `Ends` | string | `null` | Optional end of the recurrence window. |
| `Status` | string | `"ENABLE"` | `"ENABLE"`, `"DISABLE"` or `"DISABLE ON SLAVE"`. On MySQL 8.4 and later `DISABLE ON SLAVE` is created as `DISABLE ON REPLICA`, the spelling that release does not deprecate. Read the same way as `ScheduleType`, and any other value stops the deploy — falling back to `ENABLE` would switch on an event the package meant to leave off. Left out, a new event is enabled and an existing one keeps the status it has, with a warning when it is switched off: say `"ENABLE"` to switch it on. |
| `Preserve` | bool | `false` | When true the event survives its last run instead of dropping itself. Matches the engine default (`NOT PRESERVE`). |
| `Description` | string | `null` | The event's `COMMENT`. An omitted value clears a comment the server has, as the engine's own DDL does. |
| `Comment` | string | `null` | **Deprecated** alias of `Description`. Still deploys; `--Validate` reports it (`SS-DESC-002`). |
| `TimeZone` | string | `null` | The time zone `Starts`, `Ends` and `ExecuteAt` are read in, as the engine stores it: an offset such as `"+05:00"`, or a named zone on a server with time-zone tables. The deploy sets it on its session around the `CREATE` and restores the session's own zone. Omitted, the event takes the deploying session's zone and the server's value is not compared. SchemaTongs writes it unless the event's zone is `SYSTEM`. |
| `ShouldApplyExpression` | string | `null` | Conditional inclusion: an event whose predicate is false on the target is left out of that deploy. See [Conditional Application](schema-packages.md#conditional-application). |
| `SqlMode` | string | `null` | The `sql_mode` the body runs under, written as the engine reports it (`SELECT @@sql_mode` after `SET`; the engine canonicalises the list). Compared as a set of flags, so the order does not matter. The deploy sets it around the `CREATE` and restores the session's own mode. Omitted, the event takes the deploying session's mode and the server's value is not compared. SchemaTongs always writes it. |
| `VariantName` | string | `null` | Optional label for a conditional variant. Max 128 characters. |
| `Extensions` | object | `null` | Custom metadata, preserved and never read at deploy time. See [Custom Properties](custom-properties.md). |

A changed event is dropped and created again. Before that, the deploy creates the new definition as `SchemaSmith_EventCheck`, switched off, and drops it, so a definition the server refuses stops the deploy with the old event still in place. A run that is killed between the drop and the create leaves the event missing until the next deploy creates it. `--WhatIf` does not send an event's definition to the server, so it does not find such an error. If an event of your own is called `SchemaSmith_EventCheck`, a deploy that changes an event stops and names it, and drops nothing.

Removing an event from the package drops it only when `DropEventsRemovedFromProduct` is on, and only for events SchemaSmith created — one made by hand, or by a scripted `Events/` file, is never removed.

```json
{
  "Name": "nightly_purge",
  "ScheduleType": "EVERY",
  "Interval": "1 DAY",
  "Status": "ENABLE",
  "Preserve": false,
  "Definition": "DELETE FROM audit_log WHERE created_at < NOW() - INTERVAL 90 DAY"
}
```

A body of several statements goes in the same string, between `BEGIN` and `END`, with `\n` for each line break and `\"` for each double quote, as SchemaTongs writes it:

```json
{
  "Name": "nightly_archive",
  "Interval": "1 DAY",
  "Starts": "2030-01-01 02:00:00",
  "Definition": "BEGIN\n  INSERT INTO audit_archive SELECT * FROM audit_log WHERE created_at < NOW() - INTERVAL 90 DAY;\n  DELETE FROM audit_log WHERE created_at < NOW() - INTERVAL 90 DAY;\nEND"
}
```

SchemaTongs extracts the body as it was written, and a deploy compares it the same way. Up to 2026.12.0 the body came from the server's catalog, which shows a string literal with its escapes already applied: `'C:\\new'` was extracted as `'C:\new'`, another value, and on MySQL `'it''s'` as `'it's'`, which does not deploy. A deploy of a package that still holds such a body keeps the one the server has and logs a warning that names the event. Extract the events again to correct the package.

---

## Materialized View JSON Format (PostgreSQL)

Materialized views live in the `Materialized Views/` directory of each template.

| Property | Type | Default | Description |
|---|---|---|---|
| `Name` | string | | View name. |
| `Schema` | string | `"public"` | Schema name. |
| `Definition` | string | | The complete view definition SQL. |
| `Description` | string | `null` | `COMMENT ON MATERIALIZED VIEW`. See [Descriptions](table-json.md#descriptions). |
| `WithData` | bool | `true` | Whether the materialized view is populated immediately. Set to `false` for `WITH NO DATA`. |
| `Tablespace` | string | `null` | Optional tablespace. |
| `AccessMethod` | string | `null` | Storage access method. |
| `Indexes` | array | `[]` | Indexes on the materialized view, in the PostgreSQL index shape: operator classes and collations in the key, `FillFactor` written only when declared, `StorageParameters` (a change replaces the index) and `Tablespace`. |
| `ShouldApplyExpression` | string | | Conditional inclusion. |
| `VariantName` | string | | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | | Custom metadata. |

### Example

```json
{
  "Name": "active_orders",
  "Schema": "public",
  "Definition": "SELECT order_id, customer_id, order_date, total FROM public.orders WHERE status = 'active'",
  "WithData": true,
  "Indexes": [
    {
      "Name": "ux_active_orders_id",
      "Unique": true,
      "IndexColumns": "order_id"
    }
  ]
}
```

A materialized view that should be skipped for non-production environments is one `ShouldApplyExpression` away.

A materialized view the template deployed and no longer declares is dropped, unless [`DropViewsRemovedFromProduct`](configuration.md#dropviewsremovedfromproduct) is off. A view that another template of the product declares in the same database stays: that template takes it over when it deploys. An index removed from a materialized view the template still declares follows [`DropIndexesRemovedFromProduct`](configuration.md#dropindexesremovedfromproduct), and one made by hand follows [`DropUnknownIndexes`](configuration.md#dropunknownindexes), which is off by default, so it stays.

---

## Indexed View JSON Format (SQL Server)

Indexed views are defined as JSON files in the `Indexed Views/` directory of each template. Each file defines one indexed view.

| Property | Type | Description |
|---|---|---|
| `Name` | string | View name. |
| `Schema` | string | Schema name. Defaults to `"dbo"`. |
| `Definition` | string | The complete view definition SQL (the SELECT statement). |
| `Description` | string | The view's `MS_Description` extended property. See [Descriptions](table-json.md#descriptions). |
| `Indexes` | array | Indexes on the view. An indexed view must have a unique clustered index. |
| `ShouldApplyExpression` | string | Conditional inclusion. |
| `VariantName` | string | Optional label for a conditional variant. Appears in deployment log messages when the variant applies, and documents the intent behind the `ShouldApplyExpression`. Max 128 characters. |
| `Extensions` | object | Custom metadata. |

### Example

```json
{
  "Name": "[vw_ProductInventory]",
  "Schema": "[Production]",
  "Definition": "SELECT p.ProductID, p.Name, SUM(i.Quantity) AS TotalQuantity, COUNT_BIG(*) AS CountRows FROM Production.Product p INNER JOIN Production.ProductInventory i ON p.ProductID = i.ProductID GROUP BY p.ProductID, p.Name",
  "Indexes": [
    {
      "Name": "[IX_vw_ProductInventory]",
      "Unique": true,
      "Clustered": true,
      "IndexColumns": "[ProductID]"
    }
  ]
}
```

An indexed view the template deployed and no longer declares is dropped, unless [`DropViewsRemovedFromProduct`](configuration.md#dropviewsremovedfromproduct) is off. A view that another template of the product declares in the same database stays: that template takes it over when it deploys. An index removed from an indexed view the template still declares follows [`DropIndexesRemovedFromProduct`](configuration.md#dropindexesremovedfromproduct), and one made by hand follows [`DropUnknownIndexes`](configuration.md#dropunknownindexes), which is off by default, so it stays.

---

## Related Documentation

- [Table JSON Reference](table-json.md) -- The table format, including descriptions and partitioning
- [Schema Packages Reference](schema-packages.md) -- Package layout, default folders and quench slots
- [SchemaQuench Reference](schemaquench.md) -- Unchanged object scripts and the deploy sequence
- [Validate Reference](validate.md) -- The checks `--Validate` runs, including the declared-and-scripted conflict
