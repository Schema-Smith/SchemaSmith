# Course 3, Module 9 — Upgrading SchemaSmith between releases (lab)

Goal: take a database that SchemaSmith 2.8.0 deployed, preview what 2026.12.0 would do to it, upgrade, and prove the
upgrade's one-time work happens once. Then run the situations an upgrade really meets: a runner still on the old
release, a checkpoint the old release left behind, a breaking change, and editor schemas written by the old release.

The package, `Billing`, carries what an upgrade can touch: an `Invoice` table with a check constraint and a computed
(generated) column, a view, a procedure (a function on PostgreSQL), a run-once migration script, an `[ALWAYS]` script,
and on PostgreSQL a row-level security policy. Both scripts write a line to `UpgradeLog`, so you can count what ran.
`deploy.settings.json` targets its own database, `upgrade_m9`, and creates it if it's missing.

Each engine folder (`sqlserver/`, `postgres/`, `mysql/`, `mariadb/`) ships the `Package/`, `deploy.settings.json` and
`extras/`, the pieces you'll add as you go. `schemasmith-2.8.0.sh` runs a tool from the 2.8.0 install you'll set up
beside your current one.

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- SchemaSmith **2026.12.0 or later** is on your PATH (`schemaquench --version`).
- A bash shell.

## Step 1: Two releases, side by side

Install 2.8.0 into a folder of its own, so it doesn't replace the release on your PATH. On Linux or macOS,
`install.sh` takes the version and the folder:

```bash
curl -fsSL https://schemasmith.com/dl/install.sh | INSTALL_VERSION=2.8.0 INSTALL_DIR="$HOME/schemasmith-2.8.0" sh
```

On Windows, download the 2.8.0 release ZIP from GitHub and extract it to a folder of its own. Wherever it went, point
`SCHEMASMITH_280` at it (`export SCHEMASMITH_280=…`) if that isn't `~/schemasmith-2.8.0`. Now ask both for their
version:

```bash
# from course3-module-09
./schemasmith-2.8.0.sh schemaquench --version
schemaquench --version
```

```
SchemaQuench - Version: 2.8.0.0
SchemaQuench - Version: 2026.12.0.0
```

The numbering changed between them. Releases are now named by date: the year and month of the release, then a count
within the month (`2026.12.0`, then `2026.12.1`). The number says *when*, not how much changed. That's what the
CHANGELOG's **Breaking Changes** heading is for, in every release that has one.

## Step 2: Start where your databases are, on 2.8.0

```bash
# from course3-module-09
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS upgrade_m9"
```

Deploy with 2.8.0, twice:

```bash
# from course3-module-09/<engine>
../schemasmith-2.8.0.sh schemaquench --ConfigFile:deploy.settings.json
../schemasmith-2.8.0.sh schemaquench --ConfigFile:deploy.settings.json
```

Exit code `0` both times. The second run kindled nothing (`Kindle stamp current … skipping kindle`) and changed
nothing; only the `[ALWAYS]` script ran again. That stamp is how a database knows which release's helpers it holds:
SchemaQuench keeps a small set of helper procedures and tracking tables in each database it deploys to, and stamps the
database with a hash of them.

```bash
# from course3-module-09
../lab-sql.sh sqlserver upgrade_m9 "SELECT Stamp FROM SchemaSmith.KindleStamp"
../lab-sql.sh postgres upgrade_m9 "SELECT \"Stamp\" FROM \"SchemaSmith\".\"KindleStamp\""
../lab-sql.sh mysql upgrade_m9 "SELECT Stamp FROM SchemaSmith_KindleStamp"
../lab-sql.sh mariadb upgrade_m9 "SELECT Stamp FROM SchemaSmith_KindleStamp"
```

Note the hash. It's about to change.

## Step 3: Read the breaking changes for the hop

Before a runner moves, read **Breaking Changes** in the CHANGELOG for every release between the one you run and the
one you're moving to. From 2.8.0 to 2026.12.0 there is one, on SQL Server:

> **SQL Server: an error in a statement SchemaQuench runs for a template fails the deploy — #635.** … a folder
> `ShouldApplyExpression` that failed (a divide by zero, a missing object) read as false, so the folder was skipped
> and the run exited 0 … Each such statement now fails the template with the server's error (exit 2). **To migrate:**
> a gate that relied on erroring to skip its folder now fails the run; make the expression return false instead …

The SQL Server section after step 7 runs it. Two more things to know before any upgrade:

- **A package key a newer release added won't load on an older one.** Upgrade every runner before the package uses a
  new key.
- **The GitHub Action's tag picks the SchemaQuench version**, so moving the tag is the upgrade. Every other channel
  upgrades with its own command (the installation guide has the table). There's no migration to run.

## Step 4: Preview the upgrade

The package hasn't changed; only the release has. Preview it with 2026.12.0:

```bash
# from course3-module-09/<engine>
schemaquench --ConfigFile:deploy.settings.json --WhatIf
```

Exit code `0`:

```
Would SKIP (unchanged): …
Would SKIP (unchanged): …
Would SKIP (previously quenched): .\Package\Templates\Main\After Scripts\01 Backfill invoice notes.sql
Would APPLY: .\Package\Templates\Main\After Scripts\02 Refresh totals [ALWAYS].sql
```

Your view and routine are unchanged, the migration 2.8.0 ran is recorded and won't run again, and only the `[ALWAYS]`
script would run, as it does every time. No table, column or constraint would change.

One thing did change: the preview kindled. Every run brings the helpers up to its own release first, a `--WhatIf`
included, so the stamp now holds 2026.12.0's hash. Run the stamp query from step 2 again and compare.

## Step 5: Upgrade, then prove it's one-time

```bash
# from course3-module-09/<engine>
schemaquench --ConfigFile:deploy.settings.json
schemaquench --ConfigFile:deploy.settings.json
```

Exit code `0` both times, `Kindle stamp current … skipping kindle` both times, nothing created, changed or dropped.
Count what the scripts wrote:

```bash
# from course3-module-09
../lab-sql.sh sqlserver upgrade_m9 "SELECT Note, COUNT(*) FROM dbo.UpgradeLog GROUP BY Note ORDER BY Note"
../lab-sql.sh postgres upgrade_m9 "SELECT note, COUNT(*) FROM public.upgradelog GROUP BY note ORDER BY note"
../lab-sql.sh mysql upgrade_m9 "SELECT Note, COUNT(*) FROM UpgradeLog GROUP BY Note ORDER BY Note"
../lab-sql.sh mariadb upgrade_m9 "SELECT Note, COUNT(*) FROM UpgradeLog GROUP BY Note ORDER BY Note"
# → always ran 4 migration ran 1
```

Four runs, four `[ALWAYS]` lines; one migration line, from 2.8.0's first deploy. The upgrade re-ran nothing.

A pipeline that reads the deployment summary should know its version moved too: `schemaVersion` is `1.2` from 2.8.0
and `1.4` from 2026.12.0, which adds fields (the run's id and settings, a `reason` on each object script) and keeps
the old ones. [Course 7 Module 6](../course7-module-06) reads the summary in full.

## Step 6: A runner still on 2.8.0

Upgrades don't happen to every runner in the same minute. Deploy with 2.8.0 again, to the database 2026.12.0 just
upgraded:

```bash
# from course3-module-09/<engine>
../schemasmith-2.8.0.sh schemaquench --ConfigFile:deploy.settings.json
schemaquench --ConfigFile:deploy.settings.json
```

Exit code `0`, then `0`. 2.8.0 found a stamp that wasn't its own and re-kindled its own helpers; 2026.12.0 did the
same in turn. The installation guide sets the boundary:

> During an upgrade, a runner still on the previous release can deploy to a database the new release has touched: it
> re-installs its own helpers the same way. A release older than the previous one is not supported there, and on
> PostgreSQL it fails with `procedure ... is not unique` until the new release deploys again. Outside an upgrade, keep
> your runners on one version.

So the previous release is a safe overlap while you roll the upgrade out, not a place to stay. Every flip re-kindles,
which costs time on every deploy.

On MySQL and MariaDB the session's `sql_mode` is part of the stamp too, so a deploy from a client with a different
`sql_mode` re-kindles as well. That's a re-kindle you'll see without any upgrade; don't mistake it for one.

## Step 7: A checkpoint the old release left

A deploy that fails leaves a checkpoint, so `--ResumeQuench` can carry on from where it stopped. Have 2.8.0 fail on a
run-once script that writes to a table that doesn't exist:

```bash
# from course3-module-09/<engine>
cp "extras/03 Archive paid invoices.sql" "Package/Templates/Main/After Scripts/"
../schemasmith-2.8.0.sh schemaquench --ConfigFile:deploy.settings.json        # exit 2
```

Now the team upgrades the runner before anyone fixes the deploy. Fix the script, and resume with 2026.12.0:

```bash
# from course3-module-09/<engine>
cp "extras/03 Archive paid invoices, fixed.sql" "Package/Templates/Main/After Scripts/03 Archive paid invoices.sql"
schemaquench --ConfigFile:deploy.settings.json --ResumeQuench
```

Exit code `0`. The new release honours the old checkpoint: it skips the steps and scripts 2.8.0 finished and runs the
script that failed. It also warns, once for the database, that the checkpoint came from an older release: a 2.8.0
preview could leave a checkpoint that recorded steps it never applied. If yours came from a `--WhatIf`, delete it and
run without `--ResumeQuench`.

```bash
# from course3-module-09
../lab-sql.sh sqlserver upgrade_m9 "SELECT COUNT(*) FROM dbo.UpgradeLog WHERE Note = 'archived paid invoices'"
../lab-sql.sh postgres upgrade_m9 "SELECT COUNT(*) FROM public.upgradelog WHERE note = 'archived paid invoices'"
../lab-sql.sh mysql upgrade_m9 "SELECT COUNT(*) FROM UpgradeLog WHERE Note = 'archived paid invoices'"
../lab-sql.sh mariadb upgrade_m9 "SELECT COUNT(*) FROM UpgradeLog WHERE Note = 'archived paid invoices'"
# → 1
```

### SQL Server: the breaking change, from your side

Add a reports folder with one view, gated on a configuration table that this database doesn't have:

```bash
# from course3-module-09/sqlserver
cp -r extras/Reports Package/Templates/Main/
```

and declare the folder in `Package/Templates/Main/Template.json`'s `ScriptFolders`:

```json
{ "FolderPath": "Reports", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Views",
  "ShouldApplyExpression": "(SELECT COUNT(*) FROM dbo.ReportConfig) > 0" }
```

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" "sqlserver/Package/Templates/Main/Template.json" append ScriptFolders '{"FolderPath": "Reports", "QuenchSlot": "AfterTablesObjects", "ObjectType": "Views", "ShouldApplyExpression": "(SELECT COUNT(*) FROM dbo.ReportConfig) > 0"}' -->

Deploy with each release:

```bash
# from course3-module-09/sqlserver
../schemasmith-2.8.0.sh schemaquench --ConfigFile:deploy.settings.json
schemaquench --ConfigFile:deploy.settings.json        # exit 2
```

2.8.0 exits `0`, saying `ShouldApplyExpression evaluated false`. It didn't: the expression failed, reading a table that
isn't there, and 2.8.0 took the error for false. 2026.12.0 exits `2`:

```
Folder 'Reports' ShouldApplyExpression failed on [localhost,11433].[upgrade_m9]: Invalid object name 'dbo.ReportConfig'.
```

A gate that errors is a gate that's wrong, and now you hear about it. The fix is the CHANGELOG's: make the expression
return false instead of erroring.

```json
"ShouldApplyExpression": "OBJECT_ID(N'dbo.ReportConfig') IS NOT NULL"
```

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" "sqlserver/Package/Templates/Main/Template.json" set "ScriptFolders[FolderPath=Reports].ShouldApplyExpression" "\"OBJECT_ID(N'dbo.ReportConfig') IS NOT NULL\"" -->

```bash
# from course3-module-09/sqlserver
schemaquench --ConfigFile:deploy.settings.json
```

Exit code `0`, and the folder is skipped because the table really isn't there.

## Step 8: Editor schemas from the old release

A package carries `.json-schemas/` for the editor, written by whichever release last ran `--WriteSchemasOnly`. Write
them as 2.8.0 would, then validate with 2026.12.0:

```bash
# from course3-module-09/<engine>
SmithySettings_Product__Path=./Package ../schemasmith-2.8.0.sh schematongs --WriteSchemasOnly
schemaquench --Validate --SchemaPackagePath:./Package        # exit 2
```

Exit code `2`, with `SS-STALE-001`: the schemas are stale, because 2026.12.0 knows properties 2.8.0 didn't. Regenerate
them with the new release and validate again:

```bash
# from course3-module-09/<engine>
SmithySettings_Product__Path=./Package schematongs --WriteSchemasOnly
schemaquench --Validate --SchemaPackagePath:./Package
```

Exit code `0`. Now the teammate who hasn't upgraded yet validates the same package with 2.8.0:

```bash
# from course3-module-09/<engine>
../schemasmith-2.8.0.sh schemaquench --Validate --SchemaPackagePath:./Package
```

Exit code `2`. 2.8.0 reports `SS-STALE-001` on `tables.<engine>.schema` (and on `events.*.schema` on MySQL and
MariaDB, `sequences.*.schema` on PostgreSQL and MariaDB), plus an `SS-STALE-003` warning on `products.<engine>.schema`.
The new schemas accept values such as a foreign-key action in any case, and 2.8.0 can't tell those patterns are newer
than its own, so it calls them stale. Don't let that teammate regenerate: 2.8.0 would write the older patterns back for
everyone. Move everyone who runs `--Validate` to the new release together, or hold off regenerating `.json-schemas`
until they've moved. This is a one-time hop: from 2026.12.0 on, schemas a later release widens come back as
`SS-STALE-003`, a warning.

## Clean up

```bash
# from course3-module-09
../lab-sql.sh sqlserver master "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS upgrade_m9"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS upgrade_m9"
rm -f */Package/Templates/Main/"After Scripts"/03*
rm -rf sqlserver/Package/Templates/Main/Reports
git checkout -- .
```

`git checkout -- .` puts back `Template.json` and the editor schemas. Remove `~/schemasmith-2.8.0` when you're done
with it. With no `LogPath` set, each tool writes its log folders (`SchemaQuench.0001`, `SchemaTongs.0001` and on) into
the folder it's installed in, so this lab leaves some there for both releases. Removing the 2.8.0 folder takes its
logs with it; delete the ones beside your current release if you don't want them.

## The principle

An upgrade is a package that didn't change meeting tools that did. Read the breaking changes for the hop, preview
first, and expect the first run of the new release to re-kindle once and change nothing else. Keep every runner on one
release; the previous one may overlap while you roll out, and nothing older belongs on a database the new one touched.
