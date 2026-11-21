# Course 8, Module 8 — The record the database keeps (lab)

Goal: answer "when was this database last deployed, from which release, by whom, and how did it end?" with a query
on the database itself, no artifact store needed. Every deploy writes a row to the target's deployment record. You'll
deploy a release twice, preview it, break the next release, read the failure from JSON logs that join to the record by
run id, resume, and turn the record off.

The package is one `Shipment` table. `deploy.settings.json` targets its own database, `history_m8`, created if
missing. `extras/` holds the pieces Step 6 adds: a column, and a migration script that fails because the table it
loads doesn't exist.

| Engine | The record |
| --- | --- |
| SQL Server, PostgreSQL | `SchemaSmith.DeploymentHistory` |
| MySQL, MariaDB | `SchemaSmith_DeploymentHistory` |

## Before you start

- The [sandbox](../docker) is up (`docker compose up -d`) and verified (all four engines `PASS`).
- The CLI is on your PATH. This lab needs **2026.12.0 or later** (`schemaquench --version`); the deployment record and
  `LogFormat` arrived in that release. Until it's out, run this lab on a CLI built from `main`.

## Step 1: Start from an empty target

```bash
# from course8-module-08
../lab-sql.sh sqlserver master "IF DB_ID('history_m8') IS NOT NULL BEGIN ALTER DATABASE history_m8 SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE history_m8; END"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS history_m8 WITH (FORCE)"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS history_m8"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS history_m8"
```

## Step 2: Deploy release r1

A pipeline tells SchemaQuench which release and commit it's deploying. Here that's two switches; in CI the commit
comes from the CI system's own variables without being asked:

```bash
# from course8-module-08/<engine>
schemaquench --ConfigFile:deploy.settings.json --RunLabel:2026.12-r1 --RunCommit:4f2a9c1e
```

Exit code `0`. Now ask the database what happened:

```bash
# from course8-module-08
../lab-sql.sh sqlserver history_m8 "SELECT CONCAT(Outcome, '|', RunLabel, '|', SourceCommit, '|', ToolVersion) FROM SchemaSmith.DeploymentHistory"
../lab-sql.sh postgres history_m8 "SELECT CONCAT(\"Outcome\", '|', \"RunLabel\", '|', \"SourceCommit\", '|', \"ToolVersion\") FROM \"SchemaSmith\".\"DeploymentHistory\""
../lab-sql.sh mysql history_m8 "SELECT CONCAT(Outcome, '|', RunLabel, '|', SourceCommit, '|', ToolVersion) FROM SchemaSmith_DeploymentHistory"
../lab-sql.sh mariadb history_m8 "SELECT CONCAT(Outcome, '|', RunLabel, '|', SourceCommit, '|', ToolVersion) FROM SchemaSmith_DeploymentHistory"
# → Success|2026.12-r1|4f2a9c1e|2026.12.0.0
```

One row: how it ended, the release, the commit, and the SchemaQuench version. The row also has `StartedUtc` and
`FinishedUtc`, `ChangesApplied`, the package's content hash, `Actor` (who ran it: the CI actor, or your operating-system
user here) and `DeployedAs` (the login the database saw). Names, never credentials.

## Step 3: Deploy r1 again, and preview it

```bash
# from course8-module-08/<engine>
schemaquench --ConfigFile:deploy.settings.json --RunLabel:2026.12-r1 --RunCommit:4f2a9c1e
schemaquench --ConfigFile:deploy.settings.json --WhatIf
```

Both exit `0`. Two deploys, two rows; the preview wrote nothing (nor does `--Drift`, `--Validate`, `--TestConnection`
or `--PreviewTargets`). The second deploy found nothing to do, and its row says so:

```bash
# from course8-module-08
../lab-sql.sh sqlserver history_m8 "SELECT CONCAT(COUNT(*), ' rows, last applied ', MIN(ChangesApplied)) FROM SchemaSmith.DeploymentHistory"
../lab-sql.sh postgres history_m8 "SELECT CONCAT(COUNT(*), ' rows, last applied ', MIN(\"ChangesApplied\")) FROM \"SchemaSmith\".\"DeploymentHistory\""
../lab-sql.sh mysql history_m8 "SELECT CONCAT(COUNT(*), ' rows, last applied ', MIN(ChangesApplied)) FROM SchemaSmith_DeploymentHistory"
../lab-sql.sh mariadb history_m8 "SELECT CONCAT(COUNT(*), ' rows, last applied ', MIN(ChangesApplied)) FROM SchemaSmith_DeploymentHistory"
# → 2 rows, last applied 0
```

## Step 4: Break release r2

Release r2 adds a `TrackingNo` column and a migration script that loads a `CarrierRates` table nobody created:

<!-- walk[sqlserver]: python -I "$WALK_TOOLS/jedit.py" "sqlserver/Package/Templates/Main/Tables/dbo.Shipment.json" append Columns '{"Name": "TrackingNo", "DataType": "NVARCHAR(40)", "Nullable": true}' -->
<!-- walk[postgres]: python -I "$WALK_TOOLS/jedit.py" "postgres/Package/Templates/Main/Tables/public.shipment.json" append Columns '{"Name": "tracking_no", "DataType": "varchar(40)", "Nullable": true}' -->
<!-- walk[mysql]: python -I "$WALK_TOOLS/jedit.py" "mysql/Package/Templates/Main/Tables/Shipment.json" append Columns '{"Name": "`TrackingNo`", "DataType": "VARCHAR(40)", "Nullable": true}' -->
<!-- walk[mariadb]: python -I "$WALK_TOOLS/jedit.py" "mariadb/Package/Templates/Main/Tables/Shipment.json" append Columns '{"Name": "`TrackingNo`", "DataType": "VARCHAR(40)", "Nullable": true}' -->
```json
{ "Name": "TrackingNo", "DataType": "NVARCHAR(40)", "Nullable": true }
```

(`tracking_no` / `varchar(40)` on PostgreSQL; `` `TrackingNo` `` / `VARCHAR(40)` on MySQL and MariaDB; the line is in
`extras/column.json` for your engine.) Add it to `Columns` in the `Shipment` table file, then copy in the script and
deploy, this time asking for JSON logs:

```bash
# from course8-module-08/<engine>
mkdir -p "Package/Templates/Main/After Scripts"
cp "extras/01 Load carrier rates.sql" "Package/Templates/Main/After Scripts/"
schemaquench --ConfigFile:deploy.settings.json --RunLabel:2026.12-r2 --RunCommit:9b07d3a1 --LogFormat:json --LogPath:./logs        # exit 2
```

The newest row in the record now reads `Failed`:

```bash
# from course8-module-08
../lab-sql.sh sqlserver history_m8 "SELECT TOP (1) CONCAT(Outcome, '|', RunLabel) FROM SchemaSmith.DeploymentHistory ORDER BY StartedUtc DESC"
../lab-sql.sh postgres history_m8 "SELECT CONCAT(\"Outcome\", '|', \"RunLabel\") FROM \"SchemaSmith\".\"DeploymentHistory\" ORDER BY \"StartedUtc\" DESC LIMIT 1"
../lab-sql.sh mysql history_m8 "SELECT CONCAT(Outcome, '|', RunLabel) FROM SchemaSmith_DeploymentHistory ORDER BY StartedUtc DESC LIMIT 1"
../lab-sql.sh mariadb history_m8 "SELECT CONCAT(Outcome, '|', RunLabel) FROM SchemaSmith_DeploymentHistory ORDER BY StartedUtc DESC LIMIT 1"
# → Failed|2026.12-r2
```

## Step 5: Read the failure from the JSON log

With `LogFormat: json`, every line of the console and of `logs/SchemaQuench - Progress.log` is one JSON object. The
errors are the lines whose `level` is `error`:

```bash
# from course8-module-08/<engine>
grep '"level":"error"' "logs/SchemaQuench - Progress.log"
```

```
{"timestamp":"…","level":"error","message":"Unable to quench '.\\Package\\Templates\\Main\\After Scripts\\01 Load carrier rates.sql': …","tool":"SchemaQuench","runId":"…","logger":"progress","server":"…","database":"history_m8","template":"Main"}
```

That's the line that names the script; the others around it are the roll-up (`FAILED to quench`, `One or more database
quenches FAILED`). A line about a target carries `server`, `database` and `template` as fields. Each line carries `runId`. It's the same value as the failed row's `RunId`, and as `run.id` in
`logs/SchemaQuench - Summary.json`, so a log search, the summary and the database all point at the same run. A log
platform filters on `level` and joins on `runId` without a parse rule.

## Step 6: Fix it and resume

Take the bad script out and resume the failed run:

```bash
# from course8-module-08/<engine>
rm "Package/Templates/Main/After Scripts/01 Load carrier rates.sql"
schemaquench --ConfigFile:deploy.settings.json --RunLabel:2026.12-r2 --RunCommit:9b07d3a1 --ResumeQuench
```

Exit code `0`. The resume wrote a row of its own, `Success`, whose `ResumedFromRunId` names the failed run:

```bash
# from course8-module-08
../lab-sql.sh sqlserver history_m8 "SELECT CONCAT(r.Outcome, ' resumed ', f.Outcome) FROM SchemaSmith.DeploymentHistory r JOIN SchemaSmith.DeploymentHistory f ON f.RunId = r.ResumedFromRunId"
../lab-sql.sh postgres history_m8 "SELECT CONCAT(r.\"Outcome\", ' resumed ', f.\"Outcome\") FROM \"SchemaSmith\".\"DeploymentHistory\" r JOIN \"SchemaSmith\".\"DeploymentHistory\" f ON f.\"RunId\" = r.\"ResumedFromRunId\""
../lab-sql.sh mysql history_m8 "SELECT CONCAT(r.Outcome, ' resumed ', f.Outcome) FROM SchemaSmith_DeploymentHistory r JOIN SchemaSmith_DeploymentHistory f ON f.RunId = r.ResumedFromRunId"
../lab-sql.sh mariadb history_m8 "SELECT CONCAT(r.Outcome, ' resumed ', f.Outcome) FROM SchemaSmith_DeploymentHistory r JOIN SchemaSmith_DeploymentHistory f ON f.RunId = r.ResumedFromRunId"
# → Success resumed Failed
```

## Step 7: Turn it off

The record is on by default. `DeploymentHistory: off` writes nothing (the table stays, empty of new rows):

```bash
# from course8-module-08/<engine>
SmithySettings_DeploymentHistory=off schemaquench --ConfigFile:deploy.settings.json
```

```bash
# from course8-module-08
../lab-sql.sh sqlserver history_m8 "SELECT COUNT(*) FROM SchemaSmith.DeploymentHistory"
../lab-sql.sh postgres history_m8 "SELECT COUNT(*) FROM \"SchemaSmith\".\"DeploymentHistory\""
../lab-sql.sh mysql history_m8 "SELECT COUNT(*) FROM SchemaSmith_DeploymentHistory"
../lab-sql.sh mariadb history_m8 "SELECT COUNT(*) FROM SchemaSmith_DeploymentHistory"
# → 4
```

Still four. Rows older than `DeploymentHistoryRetentionDays` (default `400`, `0` keeps everything) are removed after
each deploy, per product.

## Clean up

```bash
# from course8-module-08
../lab-sql.sh sqlserver master "IF DB_ID('history_m8') IS NOT NULL BEGIN ALTER DATABASE history_m8 SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE history_m8; END"
../lab-sql.sh postgres postgres "DROP DATABASE IF EXISTS history_m8 WITH (FORCE)"
../lab-sql.sh mysql mysql "DROP DATABASE IF EXISTS history_m8"
../lab-sql.sh mariadb mysql "DROP DATABASE IF EXISTS history_m8"
rm -rf */logs
```

## The principle

The deployment summary is the run's own account, and it lives wherever your pipeline put it. The deployment record is
the database's account, and it stays with the database: every deploy, its release and commit, who ran it, how it ended,
and which run picked up after a failure. JSON logs carry the same run id, so the three always find each other.
