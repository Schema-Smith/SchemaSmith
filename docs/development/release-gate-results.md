# Release gate results

Where each local gate ran for a release, against which engines, and what it reported. The gate ledger in
`.git/schemasmith-gates` holds the pass for the push; this file is the standing record of it.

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
