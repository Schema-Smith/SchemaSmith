# Course 6, Module 5 — Object-level emergency patching (lab)

Goal: ship a schema change to production **fast**, as a minimal object-level patch — without a full release,
and without collateral damage. You'll see the disaster a naive hand-carved subset causes (it drops the tables
it doesn't mention), then watch **SchemaShears** build a patch that carves the same change safely: it stamps
the emitted package so the omitted objects can't be dropped. All four engines.

Module 1 fixed bad *data* as a scoped datafix; here you ship the *schema* side of
an incident response — the object-level patch that a full-product deploy would be overkill (and dangerous) for.

## Before you start

- The [sandbox](../docker) is up and verified (all four engines healthy).
- The CLI is on your PATH — `schemaquench --version` and `schemashears --version` answer **2.7.0** or later.

The lab uses two **dedicated** databases per engine — `shop_patch_canary` (where the safe patch lands) and
`shop_patch_scratch` (the throwaway where we stage the disaster) — so nothing here touches the shared Course 6
fleet. Each engine folder ships:

| Path | What it is |
| --- | --- |
| `baseline/` | The `Shop` product **before** the change (no `PriceReviewBatch` column). Deploy it to establish the owned fleet. |
| `Package/` | The `Shop` product **after** the change — SchemaShears carves the patch from this. |
| `naive-subset/` | A hand-carved subset (just the changed `OrderItem`, **unstamped**) — the disaster input. |
| `patch-manifest.txt` | The list of changed files SchemaShears includes (produced by `git diff`). |
| `quench.settings.{baseline,scratch,canary,allowdrops}.json` | Deploy settings for each step. |

## Setup: stand up an owned fleet

SchemaSmith only drops tables it **owns** (ones it deployed itself) — so first deploy the `baseline/` product to
both tenants. Create + seed them — one pair of lines per engine, each with its own seed. `lab_confirm_db` marks each
database as the lab's, and Cleanup drops only what carries that mark on your own server. A second run reuses them:

```bash
# from course6-module-05
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_confirm_db sqlserver $d; done'
for db in shop_patch_canary shop_patch_scratch; do
  ../lab-sql.sh sqlserver "$db" --file ../course6-setup/seed/sqlserver/shop.sql
done
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_confirm_db postgres $d; done'
for db in shop_patch_canary shop_patch_scratch; do
  ../lab-sql.sh postgres "$db" --file ../course6-setup/seed/postgres/shop.sql
done
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_confirm_db mysql $d; done'
for db in shop_patch_canary shop_patch_scratch; do
  ../lab-sql.sh mysql "$db" --file ../course6-setup/seed/mysql/shop.sql
done
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_confirm_db mariadb $d; done'
for db in shop_patch_canary shop_patch_scratch; do
  ../lab-sql.sh mariadb "$db" --file ../course6-setup/seed/mariadb/shop.sql
done
```

Then deploy the baseline from your engine folder:

```bash
# from course6-module-05/<engine>
schemaquench --ConfigFile:quench.settings.baseline.json      # deploys baseline/ to both tenants (takes ownership)
```

Now both tenants carry the owned `Shop` schema. Neither has `PriceReviewBatch` yet — that's the change we ship.

## The change: one column, as an emergency patch

The incident response adds a nullable `PriceReviewBatch` column to `OrderItem` (a tag for which price-review
batch touched each line). It lives in `Package/` (the "after"). `git diff` over the commit range produces the
one-line manifest we ship as `patch-manifest.txt`. Each line has to be a path inside the package, because
SchemaShears reads it against `--Source`; `-C Package` with `--relative` prints it that way, and
`--diff-filter=d` leaves out files the range deleted, which a manifest can't name:

```bash
# from course6-module-05/<engine>
git -C Package diff --name-only --diff-filter=d --relative <before> <after>
# Templates/Main/Tables/dbo.OrderItem.json
```

## Step 1: The naive disaster — carve by hand

Deploy the hand-carved subset (`naive-subset/` — just `OrderItem` + scaffolding, **no drop suppression**) to the
throwaway `shop_patch_scratch`:

```bash
# from course6-module-05/<engine>
schemaquench --ConfigFile:quench.settings.scratch.json      # SchemaPackagePath: ./naive-subset
```

Because the subset defines only `OrderItem`, SchemaSmith reads the other three tables as *removed from the
product* and drops them:

```
      Drop tables removed from the product
        Dropping table [dbo].[Customer]
        Dropping table [dbo].[Product]
        Dropping table [dbo].[SalesOrder]
FAILED to quench:
Msg 1750, Line 2: Could not create constraint or index. See previous errors.
```

Three tables gone — and the run then fails, because `OrderItem`'s foreign keys now point at tables that no
longer exist. That's the cost of carving a subset by hand. (PostgreSQL, MySQL, and MariaDB drop the same three
tables; the message wording differs by engine.)

## Step 2: Carve the patch with SchemaShears

Same change, built safely. Point SchemaShears at the full `Package/` and the manifest:

```bash
# from course6-module-05/<engine>
schemashears --Source:Package --Manifest:patch-manifest.txt --Output:patch
```

```
SchemaShears: 3 files into '…\course6-module-05\sqlserver\patch' (1 from manifest).
```

It emits only the changed object plus scaffolding — `patch/patch-build-report.txt` shows why each file is in:

```
SchemaShears patch build report
================================
Scaffolding   Product.json
Manifest      Templates\Main\Tables\dbo.OrderItem.json
Scaffolding   Templates\Main\Template.json
```

(PostgreSQL, MySQL, and MariaDB reports name their own engine's file — `public.orderitem.json`, `OrderItem.json`, and `OrderItem.json` respectively.)

And it **stamps** the emitted `patch/Product.json` so the omitted objects can't be dropped — every drop
category flips to `false`:

```json
"DropTablesRemovedFromProduct": false,
"DropColumnsRemovedFromProduct": false,
"DropUnknownIndexes": false,
"DropIndexesRemovedFromProduct": false,
"DropForeignKeysRemovedFromProduct": false,
"DropCheckConstraintsRemovedFromProduct": false,
"DropStatisticsRemovedFromProduct": false
```

It stamps only the flags your engine accepts: PostgreSQL's patch also carries
`"DropExcludeConstraintsRemovedFromProduct": false` (exclude constraints exist nowhere else), and MySQL and
MariaDB have no `DropStatisticsRemovedFromProduct` to stamp.

> **Indexed and materialized views have no flag to stamp.** This lab's package has none. In a package that does,
> a patch carrying one of a template's indexed views (SQL Server) or materialized views (PostgreSQL) drops the
> template's others. Put every file in that folder in the manifest, or none of them.

Lint it before it goes anywhere:

```bash
# from course6-module-05/<engine>
schemaquench --Validate --SchemaPackagePath:./patch
```

```
WARN [SS-FK-002] Template 'Main' / Table '[OrderItem]' / FK '[FK_OrderItem_Product]': RelatedTable '[Product]' does not resolve to any table in the package (resolved schema 'dbo'). The deploy succeeds only if it already exists on the target.
WARN [SS-FK-002] Template 'Main' / Table '[OrderItem]' / FK '[FK_OrderItem_SalesOrder]': RelatedTable '[SalesOrder]' does not resolve to any table in the package (resolved schema 'dbo'). The deploy succeeds only if it already exists on the target.
0 error(s), 2 warning(s)
```

Exit `0`. `OrderItem`'s foreign keys point at `Product` and `SalesOrder`, which the patch leaves out on
purpose -- they are already on the target -- so these two warnings are exactly what you expect here. Read them
anyway: the same warning in a package you meant to be complete is a misspelled `RelatedTable`.

## Step 3: Deploy the patch safely

Deploy the SchemaShears patch to the real canary, `shop_patch_canary`:

```bash
# from course6-module-05/<engine>
schemaquench --ConfigFile:quench.settings.canary.json       # SchemaPackagePath: ./patch
```

The `PriceReviewBatch` column is added; `Customer`, `Product`, and `SalesOrder` are **untouched** — still there,
with all their data. Confirm — each line counts the four Shop tables in the canary on one engine:

```bash
# from course6-module-05
../lab-sql.sh sqlserver shop_patch_canary "SELECT COUNT(*) FROM sys.tables WHERE name IN ('Customer','Product','SalesOrder','OrderItem')"
../lab-sql.sh postgres shop_patch_canary "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('customer','product','salesorder','orderitem')"
../lab-sql.sh mysql shop_patch_canary "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'shop_patch_canary' AND table_name IN ('Customer','Product','SalesOrder','OrderItem')"
../lab-sql.sh mariadb shop_patch_canary "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'shop_patch_canary' AND table_name IN ('Customer','Product','SalesOrder','OrderItem')"
# -> 4  (all survive; the stamp held the line)
```

And the new column — each line counts it on one engine:

```bash
# from course6-module-05
../lab-sql.sh sqlserver shop_patch_canary "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.OrderItem') AND name = 'PriceReviewBatch'"
../lab-sql.sh postgres shop_patch_canary "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'orderitem' AND column_name = 'pricereviewbatch'"
../lab-sql.sh mysql shop_patch_canary "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'shop_patch_canary' AND table_name = 'OrderItem' AND column_name = 'PriceReviewBatch'"
../lab-sql.sh mariadb shop_patch_canary "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'shop_patch_canary' AND table_name = 'OrderItem' AND column_name = 'PriceReviewBatch'"
# -> 1
```

The patch is idempotent — re-run it and nothing changes. That's an emergency schema change delivered to one
tenant fast, with no collateral.

> **A note on who deploys this.** The patch is DDL (it alters a table), so it deploys as a schema-capable
> account — *not* the least-privilege `datafix_user` from Module 1. Data hotfix → `datafix_user`; schema hotfix
> → the schema-deploy principal. Two halves of incident response, two different grants.

## Step 4: The deliberate override

Suppression is a **default**, not a cage. When you genuinely intend to drop, `--AllowDrops:<categories>` leaves
those categories enabled. Rebuild the patch allowing table drops, and deploy it to a fresh scratch. Step 1 left
`shop_patch_scratch` with three tables gone and `OrderItem` rows pointing at nothing, so rebuild it first — the
baseline cannot put foreign keys back over orphaned rows:

```bash
# from course6-module-05
bash -c '. ../lab-sql.sh && lab_remove_db sqlserver shop_patch_scratch && lab_confirm_db sqlserver shop_patch_scratch'
../lab-sql.sh sqlserver shop_patch_scratch --file ../course6-setup/seed/sqlserver/shop.sql
bash -c '. ../lab-sql.sh && lab_remove_db postgres shop_patch_scratch && lab_confirm_db postgres shop_patch_scratch'
../lab-sql.sh postgres shop_patch_scratch --file ../course6-setup/seed/postgres/shop.sql
bash -c '. ../lab-sql.sh && lab_remove_db mysql shop_patch_scratch && lab_confirm_db mysql shop_patch_scratch'
../lab-sql.sh mysql shop_patch_scratch --file ../course6-setup/seed/mysql/shop.sql
bash -c '. ../lab-sql.sh && lab_remove_db mariadb shop_patch_scratch && lab_confirm_db mariadb shop_patch_scratch'
../lab-sql.sh mariadb shop_patch_scratch --file ../course6-setup/seed/mariadb/shop.sql
```

Then, from your engine folder, restore the owned fleet, carve the override patch, and deploy it:

```bash
# from course6-module-05/<engine>
schemaquench --ConfigFile:quench.settings.baseline.json     # restore the owned fleet
schemashears --Source:Package --Manifest:patch-manifest.txt --Output:patch-allowdrops --AllowDrops:Tables
schemaquench --ConfigFile:quench.settings.allowdrops.json   # SchemaPackagePath: ./patch-allowdrops -- exit 2
```

Now `patch-allowdrops/Product.json` leaves `DropTablesRemovedFromProduct` alone (the other stamped flags stay
`false` — six on SQL Server, seven on PostgreSQL, five on MySQL and MariaDB),
and the deploy drops `Customer`, `Product` and `SalesOrder` — because you said so. Then it fails exactly as
Step 1 did, exit `2`: the patch still carries `OrderItem`, whose foreign keys point at the tables it just
dropped. (Every engine stops there; the message differs.)

That is the override doing precisely what you asked, and no more. It takes the safety net away; it does not
make the drop a good idea. Allow a category only when nothing left in the patch still depends on what it lets
go — here, that is never, which is exactly why the stamp is the default.

## Cleanup

Drop the two dedicated tenants on each engine:

```bash
# from course6-module-05
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_remove_db sqlserver $d; done'
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_remove_db postgres $d; done'
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_remove_db mysql $d; done'
bash -c '. ../lab-sql.sh && for d in shop_patch_canary shop_patch_scratch; do lab_remove_db mariadb $d; done'
```

## The principle

An emergency patch shouldn't force a choice between "deploy the whole product" (slow, risky) and "hand-carve a
subset" (fast, catastrophic). SchemaShears carves the minimal valid patch *and* stamps it so it can only add and
alter — never silently drop the objects it left out. Fast, minimal, and safe by construction. That's how you
patch one object in production without holding your breath.

With this module you can take SchemaSmith through an incident end to end: least privilege, datafix, pre-flight,
CI validation, runtime gates, and object-level emergency patching.
