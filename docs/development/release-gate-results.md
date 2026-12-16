# Release gate results

Where each local gate ran for a release, against which engines, and what it reported. The gate ledger in
`.git/schemasmith-gates` holds the pass for the push; this file is the standing record of it.

## 2026.12.0 - commit e1886c048 (tree 12da22a9f)

The last product commit. Since 6efee91b9 a MySQL or MariaDB deploy waits for the session its failed script ended to
let the deploy lock go, SchemaTongs has tests for the scripts it casts from a SQL Server catalog's server objects, and
the line-coverage count leaves out the regex engine the regex source generator writes.

| Gate | Where it ran | Engines | Result |
|---|---|---|---|
| unit | the release machine, 2026-12-16, in the suite-sqlserver run | none | Schema 4,883, SchemaQuench 1,236, SchemaTongs 530, DataTongs 150, SchemaShears 65 passed; 0 failed |
| suite-sqlserver | the release machine, 2026-12-16 | SQL Server | Schema 339, DataTongs 47, SchemaTongs 120, SchemaQuench 1,413 passed; 0 failed |
| suite-postgresql, suite-mysql | a second Windows machine, 2026-12-16, second run | PostgreSQL, MySQL, MariaDB | Schema 900, DataTongs 228, SchemaTongs 260, SchemaQuench 2,959 passed; 0 failed |
| settings | the release machine, 2026-12-16 | SQL Server, PostgreSQL, MySQL, MariaDB | 45 passed, 0 failed, 3 skipped |
| settings-floor | the release machine, 2026-12-16 | SQL Server 2017, PostgreSQL 12, MySQL 5.7, MariaDB 10.2 | 44 passed, 0 failed, 4 skipped |
| linux | the release machine, 2026-12-16 | MySQL 5.7, MariaDB 10.2 | MySQL 5.7: 1,302 passed, 0 failed, 250 skipped; MariaDB 10.2: 1,433 passed, 0 failed, 199 skipped |
| genuine old-instance sweep | the release machine, 2026-12-16 | SQL Server 2008 R2, 2012, 2014, 2016 | see [genuine-sweep-results.md](genuine-sweep-results.md) |
| floor, lctn1 | not run on this commit | | last passed on 9a1564b59; see below |

suite-postgresql and suite-mysql ran twice. The first run failed one PostgreSQL test,
`SchemaTemplateHappyPathTests.Template_Order_Is_Enforced_Shared_Completes_Before_Any_TenantBody_Iteration_Starts`, on
three client connection timeouts. The server log showed no strain, the timeout appears in no earlier run, and the one
rerun, in the table above, passed.

floor and lctn1 were not run again, by the maintainer's decision, and the push that carries this commit skips the
pre-push check for them. The change is the MySQL and MariaDB deploy-lock retake; the linux leg ran it on the same
MySQL 5.7 and MariaDB 10.2 that CI runs; lctn1 tests name-case comparison, which this code does not touch; and the
pull request's CI runs every floor engine.

The coverage gate was checked against CI's merged coverage for e8d6249a0: with the regex source generator's output
left out, and the SchemaTongs caster lines the new tests reach (measured from a local run of those tests) counted,
`scripts/check-coverage-thresholds.py` passes every project: Schema 95.9%, SchemaQuench 95.1%, SchemaTongs 94.8%,
DataTongs 96.3%, SchemaShears 100%, solution 95.5%.

## 2026.12.0 - commit 6efee91b9 (tree 69a70b397)

The last product commit. Since 5c079d146 the JSON Schema generator writes only escapes every validator accepts (with
the committed schema files written again), SQL Server builds a column list declared in JSON in its declared order, and
the SQL Server tests pass on SQL Server 2017 and on a case-sensitive server.

| Gate | Where it ran | Engines | Result |
|---|---|---|---|
| unit | a second Windows machine, 2026-12-16, in the suite-sqlserver run | none | Schema 4,883, SchemaQuench 1,234, SchemaTongs 521, DataTongs 150, SchemaShears 65 passed; 0 failed |
| suite-sqlserver | a second Windows machine, 2026-12-16 | SQL Server | Schema 339, DataTongs 47, SchemaTongs 120, SchemaQuench 1,413 passed; 0 failed |
| suite-postgresql, suite-mysql | a second Windows machine, 2026-12-16, on d3124badf, whose inputs to these gates are the same | PostgreSQL, MySQL, MariaDB | Schema 900, DataTongs 228, SchemaTongs 260, SchemaQuench 2,959 passed; 0 failed |
| settings | the release machine, 2026-12-16 | SQL Server, PostgreSQL, MySQL, MariaDB | 45 passed, 0 failed, 3 skipped |
| settings-floor | the release machine, 2026-12-16 | SQL Server 2017, PostgreSQL 12, MySQL 5.7, MariaDB 10.2 | 44 passed, 0 failed, 4 skipped |
| genuine old-instance sweep | the release machine, 2026-12-16 | SQL Server 2008 R2, 2012, 2014, 2016 | see [genuine-sweep-results.md](genuine-sweep-results.md) |
| floor, linux, lctn1 | not run on this commit | | last passed on 9a1564b59 (floor 2ff270c33423, linux and lctn1 5d5fa774fa20); see below |

floor, linux and lctn1 were not run again, by the maintainer's decision, and the push that carries this commit skips
the pre-push check for them. The change is to the JSON Schema generator and generated schema files, to three SQL
Server scripts, and to tests. These legs run no SQL Server: they test PostgreSQL, MySQL and MariaDB behaviour by
version, and the pull request's CI runs the floor engines and the `lower_case_table_names=1` leg.

The whole SQL Server integration suite also ran as CI runs it, one container per server with CI's setup, on
d3124badf: on SQL Server 2017 (14.0.3580.5), 1,821 passed and 1 failed; on SQL Server 2025 (17.0.5075.4) with
`Latin1_General_CS_AS`, 1,942 passed and 0 failed. The one failure was a clustered key declared `[V],[W]` built as
`(W,V)`, which 6efee91b9 fixes; with the fix, that test passed 30 runs of 30 on the same SQL Server 2017.

## 2026.12.0 - commit 5c079d146 (tree 756187ebc)

The last product commit. The gates its changes reach ran on it; the others' inputs are unchanged since 9a1564b59, so
their results below that commit stand.

| Gate | Where it ran | Engines | Result |
|---|---|---|---|
| unit | the release machine, 2026-12-16; and a second Windows machine, 2026-12-16, in the suite-sqlserver run | none | Schema 4,868, SchemaQuench 1,234, SchemaTongs 521, DataTongs 150, SchemaShears 65 passed; 0 failed |
| suite-sqlserver | a second Windows machine, 2026-12-16 | SQL Server | Schema 339, DataTongs 47, SchemaTongs 120, SchemaQuench 1,413 passed; 0 failed |
| settings | the release machine, 2026-12-16 | SQL Server, PostgreSQL, MySQL, MariaDB | 45 passed, 0 failed, 3 skipped |
| settings-floor | the release machine, 2026-12-16 | SQL Server 2017, PostgreSQL 12, MySQL 5.7, MariaDB 10.2 | 44 passed, 0 failed, 4 skipped |
| genuine old-instance sweep | the release machine, 2026-12-16 | SQL Server 2008 R2, 2012, 2014, 2016 | see [genuine-sweep-results.md](genuine-sweep-results.md) |
| suite-postgresql, suite-mysql, floor, linux, lctn1 | unchanged since 9a1564b59 | | as recorded for 9a1564b59 below |

## 2026.12.0 - commit 9a1564b59 (tree 5d44db03b)

| Gate | Where it ran | Engines | Result |
|---|---|---|---|
| unit | a second Windows machine, 2026-12-15 | none | Schema 4,868, SchemaQuench 1,234, SchemaTongs 521, DataTongs 150, SchemaShears 65 passed; 0 failed |
| suite-sqlserver, suite-postgresql, suite-mysql | a second Windows machine, 2026-12-15, the same run as unit | SQL Server 2022 CU28-GDR (16.0.4335.5), PostgreSQL 18.7, MySQL 8.0.46, MariaDB 11.4.14 | Schema 1,239, DataTongs 279, SchemaTongs 380, SchemaQuench 4,356 passed; 0 failed |
| linux | a second Windows machine, 2026-12-15 | MySQL 5.7, MariaDB 10.2 | MySQL 5.7: 260, 893, 78, 71 passed; MariaDB 10.2: 329, 948, 81, 75 passed; 0 failed |
| lctn1 | a second Windows machine, 2026-12-15 | MySQL 8.0, MariaDB 11.4, both with `lower_case_table_names=1` | MySQL 8.0: 319, 980, 86, 92 passed; MariaDB 11.4: 353, 988, 92, 93 passed; 0 failed |
| settings | a second Windows machine, 2026-12-15 | SQL Server, PostgreSQL, MySQL, MariaDB | 45 passed, 0 failed, 3 skipped |
| settings-floor | a second Windows machine, 2026-12-15 | SQL Server 2017, PostgreSQL 12, MySQL 5.7, MariaDB 10.2 | 44 passed, 0 failed, 4 skipped |
| floor | the release machine, 2026-12-15 | 31 bands: mariadb 10.2, 10.2.13, 10.2.21, 10.4, 10.6, 10.6.8, 11.4, 11.8, 12.3, 13, 13.0, 13.1; mysql 5.7, 5.7.16, 5.7.21, 8.0.11, 8.0.12, 8.0.15, 8.0.22, 8.0, 8.4, 9.7, 26; postgres 12 to 19 | every band green: 124 project runs, 0 failed |
| genuine old-instance sweep | the release machine, 2026-12-15 | SQL Server 2008 R2, 2012, 2014, 2016 | see [genuine-sweep-results.md](genuine-sweep-results.md) |

The settings gates ran against servers the gate starts and removes itself. The three suite gates use the demo engines
named above. Counts are each project's passed tests; skips are the tests that do not apply to that engine or version.
