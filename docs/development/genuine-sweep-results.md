# Genuine-binary sweep results

Appended by `scripts/run-genuine-sweep.sh`. CI cannot run this sweep -- no pre-2017 SQL
Server Linux image exists -- so this file is the standing evidence that it ran, and against what.

## 2026-08-26T17:26:17Z - commit 435c1d66

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 10 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 25 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 7 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-08-27T20:29:55Z - commit 50605d09

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 19 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 29 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 27 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 8 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-08-27T20:34:32Z - modern bands - commit 80b0d96d

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest @ 14340 | NEVER READY | full SqlServer category |
| mcr.microsoft.com/mssql/server:2022-latest @ 14342 | NEVER READY | full SqlServer category |
| mcr.microsoft.com/mssql/server:2025-latest @ 14345 | NEVER READY | full SqlServer category |

> **The NEVER READY rows above are a tooling failure, not a product finding.** The readiness probe
> passed `$SQLCMD` to `docker exec` as a bare argv entry, and Git Bash rewrote it to
> `C:/Program Files/Git/opt/...` before docker saw it, so no band could ever report ready. Fixed in
> `scripts/run-modern-band-sweep.sh` (every container-side path now goes inside an `sh -c` string), and
> the script now exits non-zero instead of 0 when a band did not run. Real results follow below.

## 2026-08-27T21:14:36Z - commit aa26d3ad

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 10 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 22 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 24 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 6 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-08-27T21:17:52Z - modern bands - commit 527f5213

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3540.1) | **Failed!** - 508 failed, 98 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4260.1) | **Failed!** - 508 failed, 98 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.4075.5) | **Failed!** - 508 failed, 98 passed across 4 assemblies | full SqlServer category, 0 failed |


> **These three rows originally read `Passed!`. They were wrong, and the bug was in the sweep.**
> The row recorded only the FIRST assembly to finish -- `Schema.IntegrationTests`, 50/50 green --
> while `SchemaQuench.IntegrationTests` failed 464/464 and `SchemaTongs.IntegrationTests` 44/59 in
> the same band. Corrected above to the real aggregate; the script now sums every assembly and
> refuses to exit 0 on a `Failed!` row.
>
> **The 508 failures are NOT a product finding.** Every one is `OneTimeSetUp` failing with
> *"Full-Text Search is not installed"* (error 7609): these bands are stock
> `mcr.microsoft.com/mssql/server` containers, and nothing installs the full-text component the
> SQL Server fixtures require. CI installs `mssql-server-fts` explicitly; the local demo server
> builds it in. **The modern bands remain UNCERTIFIED for this commit** -- see the header of
> `scripts/run-modern-band-sweep.sh` for what has to change before they mean anything.
## 2026-08-27T22:11:47Z - commit 019ff5ae

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 19 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 36 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 28 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 9 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-08-30T08:33:10Z - modern bands - commit 8c062adf

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest @ 14340 | SEMANTIC DB PROVISION FAILED | full SqlServer category |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4265.3) @ 14342 | Passed! - 0 failed, 606 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.4075.5) @ 14345 | Passed! - 0 failed, 606 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-08-30T09:50:06Z - modern bands - commit f7b554fd

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3540.1) @ 14340 | Passed! - 0 failed, 605 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4265.3) @ 14342 | Passed! - 0 failed, 606 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.4075.5) @ 14345 | Passed! - 0 failed, 606 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-02T10:19:12Z - commit 801a9c48

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 49 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 1 m - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 27 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-02T13:53:25Z - commit 44ee7087

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 8 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-02T14:36:41Z - commit 36b7a6cc

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 23 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 8 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-03T19:37:14Z - commit 2f4f47df

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 29 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-04T04:15:06Z - commit ea033a2a

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 13 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 25 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 30 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 7 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-04T04:27:17Z - commit adc60090

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 29 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 9 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-06T00:19:39Z - commit 1c40a0d1

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 12 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 25 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 7 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-06T10:24:40Z - modern bands - commit 4629da33

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3540.1) @ 14340 | Passed! - 0 failed, 683 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4265.3) @ 14342 | Passed! - 0 failed, 697 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.4075.5) @ 14345 | Passed! - 0 failed, 699 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-06T20:44:09Z - commit 5ffd7ac3

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 15 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 1 m 39 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 30 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 9 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-06T20:55:13Z - modern bands - commit 24aa9fdf

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3540.1) @ 14340 | Passed! - 0 failed, 683 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4265.3) @ 14342 | Passed! - 0 failed, 697 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.4075.5) @ 14345 | Passed! - 0 failed, 699 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-07T09:42:14Z - commit 3d37e817

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 7 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-09T21:16:47Z - commit 9ce0dd2e

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 30 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 30 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 25 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 8 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-09T21:51:01Z - commit b7ca6ee4

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 25 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 7 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-10T16:35:53Z - commit 959e9ce6

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 2 m 11 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 2 m 12 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 56 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     4, Skipped:     4, Total:     8, Duration: 42 s - Schema.IntegrationTests.dll (net10.0) | 4 passed / 4 skipped |

## 2026-09-17T14:55:34Z - commit 9930b35b

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 24 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 33 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-18T08:25:40Z - commit 5726ebdd

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 23 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 52 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 34 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-18T11:00:02Z - commit af975828

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 20 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 46 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 34 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-20T18:57:01Z - commit 0357b2e9

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 23 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 48 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 50 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 34 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-22T15:07:15Z - commit 0e94ede2

| Target | Result | Expected |
|---|---|---|
| SQL Server @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 22 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 50 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 35 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-23T10:35:02Z - modern bands - commit 368eb3fc

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3550.4) @ 14340 | Passed! - 0 failed, 754 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-latest (15.0.4490.9) @ 14341 | Passed! - 0 failed, 755 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4295.3) @ 14342 | Passed! - 0 failed, 768 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.5005.3) @ 14345 | Passed! - 0 failed, 770 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-23T11:56:04Z - commit 368eb3fc

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 39 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 1 m - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 50 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 37 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-24T21:17:56Z - commit dfbc4923

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 1 m 20 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 1 m 12 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 2 m 14 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-30T01:46:40Z - modern bands - commit 25d7da1a

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3550.4) @ 14340 | Passed! - 0 failed, 789 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-latest (15.0.4490.9) @ 14341 | Passed! - 0 failed, 790 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4295.3) @ 14342 | Passed! - 0 failed, 803 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.5005.3) @ 14345 | Passed! - 0 failed, 805 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-30T03:17:07Z - commit 25d7da1a

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 20 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 46 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 47 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-09-30T19:11:13Z - modern bands - commit 2fc52638

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3550.4) @ 14340 | Passed! - 0 failed, 806 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-latest (15.0.4490.9) @ 14341 | Passed! - 0 failed, 807 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4295.3) @ 14342 | Passed! - 0 failed, 820 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.5005.3) @ 14345 | Passed! - 0 failed, 822 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-09-30T21:25:55Z - commit 2fc52638

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 54 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 56 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 1 m 19 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 32 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-09T19:12:38Z - commit e2eee678

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 54 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 1 m 4 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 37 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-09T22:19:57Z - commit 8a598e8e

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 23 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 51 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 55 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 37 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-11T10:57:10Z - commit 06288f60

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 22 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 32 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 28 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-12T20:12:45Z - commit 173b659a

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 26 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 34 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 36 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-13T00:36:21Z - commit 7d320462

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 24 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 32 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 34 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-13T01:22:44Z - modern bands - commit 62d463fe

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3550.4) @ 14340 | Passed! - 0 failed, 916 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |

## 2026-10-13T02:04:26Z - commit 62d463fe

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     6, Skipped:     5, Total:    11, Duration: 24 s - Schema.IntegrationTests.dll (net10.0) | 6 passed / 5 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 31 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 35 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     7, Skipped:     4, Total:    11, Duration: 28 s - Schema.IntegrationTests.dll (net10.0) | 7 passed / 4 skipped |

## 2026-10-21T12:26:28Z - modern bands - commit 4ae183c7b

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3560.2) @ 14340 | Failed! - 8 failed, 1124 passed across 4 assemblies (exit 1) + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-latest (15.0.4500.2) @ 14341 | Failed! - 5 failed, 1129 passed across 4 assemblies (exit 1) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4305.5) @ 14342 | Passed! - 0 failed, 1163 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.5015.4) @ 14345 | Passed! - 0 failed, 1189 passed across 4 assemblies | full SqlServer category, 0 failed |

The 2017 and 2019 failures were all in the tests (ledger tables, a resumable CREATE INDEX and edge constraints assumed SQL Server 2022) and are fixed in d84621b9d. Re-run on those two bands at d84621b9d, filtered to the changed tests: 2017 6 passed / 5 skipped (ledger and resumable CREATE INDEX), 2019 7 passed / 4 skipped (ledger), 0 failed on both. d84621b9d changes no product code.

## 2026-10-21T19:04:54Z - commit d84621b9d

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 49 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 31 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 14 m 23 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 5 m 35 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-21T21:34:24Z - commit 39f9a01c3

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 3 m 48 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 3 m 14 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 3 m 32 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 8 m 24 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-21T22:59:34Z - commit ee0784123

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 34 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 57 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 57 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-24T09:15:03Z - modern bands - commit c2abbdb47

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-latest (14.0.3560.2) @ 14340 | Passed! - 0 failed, 1161 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-latest (15.0.4500.2) @ 14341 | Passed! - 0 failed, 1164 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-latest (16.0.4305.5) @ 14342 | Passed! - 0 failed, 1199 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-latest (17.0.5035.5) @ 14345 | Passed! - 0 failed, 1225 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-10-24T12:48:52Z - commit c2abbdb47

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 9 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | FAILED (exit 1): Failed!  - Failed:     1, Passed:    14, Skipped:     6, Total:    21, Duration: 1 m 35 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | FAILED (exit 1): Failed!  - Failed:     1, Passed:    14, Skipped:     6, Total:    21, Duration: 1 m 46 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | FAILED (exit 1): Failed!  - Failed:     1, Passed:    15, Skipped:     5, Total:    21, Duration: 1 m 31 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-24T12:58:53Z - commit d318b4a20

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 7 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 25 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 32 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 35 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-24T15:46:08Z - commit af7427451

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 14 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 30 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 39 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-24T17:36:54Z - commit 9732ac5d6

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 4 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 22 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 27 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 28 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-10-29T22:18:37Z - modern bands - commit 47a1a1067

| Target | Result | Expected |
|---|---|---|
| mcr.microsoft.com/mssql/server:2017-CU31-GDR19-ubuntu-18.04 (14.0.3560.2) @ 14340 | Passed! - 0 failed, 1193 passed across 4 assemblies + SEMANTIC COVERAGE SKIPPED (no semanticsdb) | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2019-CU32-GDR12-ubuntu-20.04 (15.0.4500.2) @ 14341 | Passed! - 0 failed, 1198 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2022-CU27-GDR1-ubuntu-22.04 (16.0.4305.5) @ 14342 | Passed! - 0 failed, 1235 passed across 4 assemblies | full SqlServer category, 0 failed |
| mcr.microsoft.com/mssql/server:2025-CU10-ubuntu-24.04 (17.0.5035.5) @ 14343 | Passed! - 0 failed, 1261 passed across 4 assemblies | full SqlServer category, 0 failed |

## 2026-10-30T00:23:06Z - commit 47a1a1067

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 50 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 4 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 6 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 8 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-09T16:47:31Z - commit 96cd0a747

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | FAILED (exit 1): Failed!  - Failed:    15, Passed:     0, Skipped:     6, Total:    21, Duration: 9 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 14 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 18 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 18 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-09T18:23:24Z - commit 2d6fe10ce

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 7 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 16 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 15 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 19 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-12T17:30:08Z - commit dff1bae71

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 56 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 11 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 13 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 16 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-13T02:06:15Z - commit da9678349

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 14 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 34 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 37 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 40 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-13T22:09:23Z - commit d2272f14f

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 58 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 14 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 18 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 19 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-14T15:02:50Z - commit a83fb5251

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 2 m 10 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 2 m 29 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 30 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 28 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-11-18T07:20:52Z - commit 35360f5f9

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 3 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 47 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    15, Skipped:     6, Total:    21, Duration: 1 m 47 s - Schema.IntegrationTests.dll (net10.0) | 15 passed / 6 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    16, Skipped:     5, Total:    21, Duration: 1 m 25 s - Schema.IntegrationTests.dll (net10.0) | 16 passed / 5 skipped |

## 2026-12-15T11:50:37Z - commit 9a1564b59

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 18 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 32 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-16T05:08:11Z - commit a9dd2bf5c

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 54 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 2 m 5 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 2 m 5 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-16T07:11:36Z - commit 5c079d146

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 21 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 46 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 50 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 1 m 53 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-16T15:41:21Z - commit 6efee91b9

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 21 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 33 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 38 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 1 m 49 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-16T19:47:11Z - commit e1886c048

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 17 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 34 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 39 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 1 m 40 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-19T19:59:35Z - commit b0531873d

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 51 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 2 m 56 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 2 m 27 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 2 m 24 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-19T22:24:40Z - commit efa6f2c7c

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 40 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 3 m 15 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 22 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 2 m 47 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 5 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 2 m 26 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-20T00:55:35Z - commit 123c814be

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 23 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    22, Skipped:     6, Total:    28, Duration: 1 m 37 s - Schema.IntegrationTests.dll (net10.0) | 22 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    21, Skipped:     7, Total:    28, Duration: 1 m 41 s - Schema.IntegrationTests.dll (net10.0) | 21 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-21T15:16:36Z - commit a6e323d85

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 43 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 7 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 7 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-21T18:03:00Z - commit 829ef5291

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 34 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 8 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 11 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-21T21:42:57Z - commit 480672537

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 33 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 12 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 10 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-22T16:53:26Z - commit a0673d12d

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 40 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 4 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 8 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 13 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-23T11:40:32Z - commit 43692a5da

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 43 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 3 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 11 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 10 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-23T14:43:51Z - commit a845289e7

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 1 m 50 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 37 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    25, Skipped:     6, Total:    31, Duration: 2 m 34 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    24, Skipped:     7, Total:    31, Duration: 2 m 16 s - Schema.IntegrationTests.dll (net10.0) | 24 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-23T15:48:29Z - commit beff49926

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 51 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 34 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 31 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 32 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-23T23:23:49Z - commit 5d770305b

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 36 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 56 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-24T00:32:02Z - commit 8704d9c00

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 41 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 58 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-24T08:05:06Z - commit 410281158

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 38 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 56 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 6 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-24T20:15:21Z - commit f3e168020

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 48 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 3 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-25T04:42:40Z - commit b70072d32

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 58 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 20 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 26 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 26 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-25T09:04:39Z - commit eaa64c7af

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 39 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 56 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 4 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-25T16:28:27Z - commit 889e69beb

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 22 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 54 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 1 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |

## 2026-12-27T07:57:42Z - commit 11b8257fd

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 44 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 34 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 7 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 22 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| 2008 emit-guard cert @ 14330 | Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 13 s - SchemaQuench.IntegrationTests.dll (net10.0) | every test passed |

## 2026-12-28T18:35:04Z - commit 39dfb88aa

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 45 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 5 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 7 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| 2008 emit-guard cert @ 14330 | Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 12 s - SchemaQuench.IntegrationTests.dll (net10.0) | every test passed |

## 2026-12-29T03:04:43Z - commit bdebda370

| Target | Result | Expected |
|---|---|---|
| SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 1 m 55 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2008 R2 (major 10) @ 14330 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 2 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2012 (major 11) @ 14331 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 2 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:    26, Skipped:     6, Total:    32, Duration: 2 m 9 s - Schema.IntegrationTests.dll (net10.0) | 26 passed / 6 skipped |
| SchemaTongs extraction, SQL Server 2014 (major 12) @ 14332 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:    25, Skipped:     7, Total:    32, Duration: 2 m 10 s - Schema.IntegrationTests.dll (net10.0) | 25 passed / 7 skipped |
| SchemaTongs extraction, SQL Server 2016 (major 13) @ 14333 | Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 3 s - SchemaTongs.IntegrationTests.dll (net10.0) | 1 passed / 0 skipped |
| 2008 emit-guard cert @ 14330 | Passed!  - Failed:     0, Passed:     5, Skipped:     0, Total:     5, Duration: 13 s - SchemaQuench.IntegrationTests.dll (net10.0) | every test passed |
