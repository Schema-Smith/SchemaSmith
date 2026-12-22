# How We Test

SchemaSmith changes the schema of databases people depend on, across four engines and every version of each one we
support. A tool in that position earns trust with evidence, not adjectives. This page lists what runs before code
reaches `main`, what runs before a release can be produced, and the principles that decide whether a test counts.
Every check named here is in the repository: the CI workflow (`.github/workflows/continuous-integration.yml`), the
local gate scripts under `scripts/`, and the release workflow's `REQUIRED_CHECKS` list in
`.github/workflows/release.yml`.

## The CI matrix

Every pull request and every push to `main` that changes code or tests builds the solution, runs the unit tests and
then runs the full integration suite against real database servers in containers. Pull requests run a cut-down matrix:
each engine's newest and oldest supported version, which is where version-specific defects collect. A merge to `main`
runs every leg.

| Engine | Merge to `main` | Pull request | Local only, before a release |
|---|---|---|---|
| SQL Server | 2017, 2019, 2022, 2025 | 2017, 2025 | 2008 R2, 2012, 2014, 2016 (genuine binaries) |
| PostgreSQL | 12, 13, 14, 15, 16, 17, 18, 19 | 12, 19 | |
| MySQL | 5.7.16, 5.7, 8.0.11, 8.0, 8.4, 9.7, 26 | 5.7, 26 | 5.7.21, 8.0.12, 8.0.15, 8.0.22 |
| MariaDB | 10.2, 10.6, 11.4, 11.8, 12.3, 13 | 10.2, 13 | 10.2.13, 10.2.21, 10.4, 10.6.8, 13.0 |
| `lower_case_table_names=1` | MySQL 8.0, MariaDB 11.4 | MySQL 8.0 | |

That is 27 integration legs on a merge.

> **Note:** SQL Server 2008 R2, 2012, 2014 and 2016 are tested only locally because Microsoft publishes no Linux
> container image for them, and CI runners start database servers as Linux containers. They run as real Windows
> installations before every release; see [Genuine old SQL Server](#genuine-old-sql-server) for why a modern server at an
> old compatibility level cannot stand in for them. The MySQL and MariaDB versions in that column do have images. CI runs
> each supported version line at its newest patch, plus the supported floor patch; these are further patch-level
> boundaries inside those lines, so the local floor sweep runs them instead; [Floors and bands](#floors-and-bands) says what each one guards.

- **No floating legs.** Every leg names a fixed version, never `latest`. SQL Server legs pin an exact cumulative
  update; the other engines pin a version line (`18`, `8.0`, `11.4`). The SQL Server 2025 leg runs under a
  case-sensitive server collation (`Latin1_General_CS_AS`), so a name compared in the wrong case fails there.
- **Patch floors.** `5.7.16` and `8.0.11` are the oldest supported patches, not just the oldest lines. Features that
  arrive inside a release line are gated by patch level, and only a leg at the floor patch proves the gate works.
- **Engine Ceiling Ratchet.** This check asks each engine's newest published image which version it is and fails when
  no pinned leg covers it. A new engine release is found the week it ships, not when a user reports it.
- **Coverage Gate.** It merges line coverage from the unit job and every integration leg and fails the build when any
  product assembly, or the solution as a whole, drops below its threshold (`scripts/check-coverage-thresholds.py`).
- **Package linter.** The `--Validate` tests run in the unit job, and every shipped demo package is checked against its
  committed editor schema.

## Floors and bands

The containers a developer runs day to day are modern versions, so a green local run says nothing about the oldest
versions we support. The floor sweep (`scripts/run-floor-sweep.sh`) stands up the oldest supported version of each
engine, plus a band at every version where SchemaSmith's behaviour changes, with the same credentials and setup scripts
CI uses, and runs all four integration projects against each one.

It covers every leg CI runs on a merge, and refuses to start if CI gains a leg it has no band for. It also covers
versions CI does not run, each one a boundary where a feature or a workaround switches on:

- MariaDB 10.2.13, the patch from which data delivery is correct, and 10.2.21, the last patch before `CHECK`
  constraints.
- MariaDB 10.4, system versioning without the 10.5 partitioning forms.
- MariaDB 10.6.8, a patch with the `JSON_TABLE` bugs SchemaSmith routes around. It is the only leg that runs the
  workaround against an engine that needs it.
- MariaDB 13.0. CI's leg follows the 13 line, which is at 13.1 now.
- MySQL 5.7.21, the last patch before `JSON_ARRAYAGG`.
- MySQL 8.0.12, 8.0.15 and 8.0.22, on either side of the 8.0 patch gates: instant column changes arrive at 8.0.12,
  `CHECK` constraints at 8.0.16 and invisible columns at 8.0.23.

`scripts/run-modern-band-sweep.sh` does the same for the SQL Server versions that have Linux images.

## Genuine old SQL Server

SQL Server 2008 R2 through 2016 have no Linux container image, so no CI runner can start one. Setting a modern server
to an old compatibility level does not stand in for them: compatibility level changes how some T-SQL behaves, but the
server keeps its modern catalog views, functions and binding rules. What a genuine 2008 R2-2016 server lacks, such as
catalog columns that arrive in 2017, or the `CREATE`-time binding of XML methods before 2016, only shows on the real
binary.

So the genuine-binary sweep (`scripts/run-genuine-sweep.sh`) runs against real SQL Server 2008 R2, 2012, 2014 and 2016
instances before every release push: deploys, repeat deploys and changes to existing tables, and a SchemaTongs extraction
of every object type. Each result is appended to
[`docs/development/genuine-sweep-results.md`](../../development/genuine-sweep-results.md), which is the public record of
what ran and against which commit. CI cannot run the sweep, but it can check the record: the **Genuine Sweep Record**
check fails when product code or engine scripts have changed since the newest commit the record names. Every
integration leg waits on that check, so the matrix does not run on a tree whose old-binary behaviour is unproven.

## Legs that change the environment

A few classes of defect only appear under conditions the standard legs never create, so they get legs of their own.

- **Linux.** CI runs the tests on Linux. The local Linux leg (`scripts/run-linux-leg.sh`) builds and tests the
  committed tree inside a .NET SDK container, against MySQL 5.7 and MariaDB 10.2 with CI's connection settings. A test
  run on Windows passes anything that names a file by a database's declared spelling, because NTFS ignores case;
  Linux does not.
- **Case-folded names.** Every other leg runs with `lower_case_table_names=0`. The `lower_case_table_names=1` legs
  (`scripts/run-lctn1-legs.sh`, and their two CI legs) run a server that stores database and table names in lowercase,
  where a name compared by its declared spelling stops matching.
- **Turkish casing.** In Turkish, i and I are different letters, so a value upper-cased by the database's collation or
  the host's culture stops matching. Every engine runs the enumerated-value convergence tests a second time in a
  Turkish database: SQL Server `Turkish_100_CS_AS`, PostgreSQL ICU `tr-TR` (15 and later), MySQL and MariaDB
  `utf8mb4_turkish_ci`. PostgreSQL's operating-system locale `tr_TR.UTF-8`, which the stock images lack, runs on the
  disposable server, which generates it. The validation and script-loading unit tests run again under the Turkish
  culture; the build rejects a culture-dependent string call in product code, and a unit test rejects a case-insensitive
  regular expression that is not culture-invariant.
- **Disposable servers.** Tests that change a server, such as server settings (including settings that wait for a
  restart) or server-level objects, would outlive themselves on a shared server. They skip themselves everywhere except
  `scripts/run-server-settings-legs.sh`, which gives each engine its own throwaway, memory-capped container, at the
  modern versions and again at the floors (`FLOOR=1`).
- **Special server setups.** At-rest encryption (`scripts/run-encryption-sweep.sh`) and InnoDB `DATA DIRECTORY`
  placement (`scripts/run-datadir-sweep.sh`) need server configuration the stock images lack, so they run against
  purpose-built images.

## The pre-push hook and the gate ledger

The local gates are enforced by a pre-push hook, installed once per clone with `bash scripts/install-git-hooks.sh`.
Each gate script records its pass in a ledger, against a hash of the inputs that gate depends on.
`scripts/gate-inputs.json` maps paths to gates: shared code reaches every gate, and one engine's scripts and tests reach
only that engine's gates. The unit gate takes minutes and its tests read the documentation, the demos and the scripts
too, so nearly every file reaches it; an edit to the documentation reaches nothing else. A unit test holds the map to
what the gates run: every file a gate's tests need is among its inputs, and every test belongs to a gate.
`python3 scripts/gate_ledger.py status` shows which gates have passed, and `python3 scripts/gate_ledger.py why floor`
which changed files made one stale. The hook refuses a push while
any gate the branch's changes reach has not passed on what the push carries. Before any test sweep starts,
`python3 scripts/pretest.py` must pass on the exact tree under test: in seconds it runs the lint for the code-quality
patterns CI's review bot flags, the copyright-header check, and the demo-schema check (every shipped package file
against its committed editor schema, in Node.js as the pull request's workflow runs it, because an editor's regular
expressions reject some patterns .NET accepts), then writes the marker every gate script looks for. A
clone can add its own checks to it with `git config schemasmith.pretestExtraChecks "<command>"`; the command runs from
the repository root, and the marker is written only when it passes too. A partial run, such as one engine or a test
filter, records nothing.

### Running the gates yourself

Every local gate except one runs on any machine with Docker, the .NET SDK, Python 3 and bash (Git Bash on Windows):

- **`scripts/run-gate.sh`** runs against the four engine stacks under `Demos/` (`docker compose up demoserver -d` in
  each engine's folder). The tests connect with each test project's `test.settings.json`, whose ports and logins
  match the stacks' `.env` defaults. With the PostgreSQL suite it also runs the tests that need the pgvector
  extension, in a container of the official pgvector image that it starts and removes (`scripts/run-pgvector-leg.sh`),
  It collects coverage and holds a full run to CI's coverage thresholds, so a run that would fail the Coverage Gate
  fails here first (it needs ReportGenerator: `dotnet tool install -g dotnet-reportgenerator-globaltool`). A run
  limited with `GATE_ENGINES` prints the thresholds without enforcing them, since the engines it skips cover code too.
  `GATE_ENGINES=none` runs the unit gate alone, in minutes and with no database.
- **`scripts/run-changed-tests.sh`** is the quick look before a long sweep: it runs the integration tests a change
  touches on the oldest and the newest version of each engine they belong to, in throwaway containers. It records no pass.
- **The floor, Linux, `lower_case_table_names=1` and disposable-server sweeps** start their own throwaway containers
  and remove them when they finish. They take hours, not minutes, and need memory for one engine container at a time.
- **The genuine-binary sweep** is maintainer-only: it needs licensed SQL Server 2008 R2-2016 installations, which no
  container provides.
- **The FILESTREAM leg** (`scripts/run-filestream-leg.sh`) needs a Windows SQL Server with FILESTREAM enabled, which
  SQL Server on Linux refuses, so no container or CI leg can run it. Any edition works, Express included. The script
  fails when fewer tests pass than it expects, so a server with FILESTREAM off cannot read as green.

### What a pull request needs

| Who | What runs |
|---|---|
| **Any pull request** | The CI matrix above, the Coverage Gate, the copyright header check and CodeQL. CI must be green before review. |
| **A change to engine behaviour** | Also the Genuine Sweep Record. A maintainer runs the genuine sweep on the branch and commits its record, because the old binaries are not something a contributor can be asked to install. |
| **Maintainers, before a release-ready push** | The full local schedule, in this order: pre-test checks, the four-engine suite (`scripts/run-gate.sh`), the floor sweep, the Linux leg, the `lower_case_table_names=1` legs, the disposable-server legs at modern and floor versions, then the genuine sweep, last, on the exact commit being pushed. |

For a contributor, `python3 scripts/pretest.py` then `bash scripts/run-gate.sh` is the local check that matters most:
it runs every unit test and the full integration suite on all four engines. CI then runs the matrix. See
[CONTRIBUTING.md](../../../CONTRIBUTING.md#running-tests).

## What makes a test count

A green run is only as good as the tests in it. These principles decide whether a test is finished.

- **Outcome, not mechanism.** A test asserts what the user gets, such as the data that survives or the column that
  arrives, not which internal call was made. The question it must answer: if this broke the way a user would notice,
  would the test fail? A test that pins the mechanism passes over the defect it exists to catch.
- **Mutation-verified fixes.** Before a fix counts, it is reverted and the test that pins it is run, and it must
  fail, with a message that says what is wrong. A test written after the code routinely passes for reasons unrelated to
  the bug.
- **Intermittent is broken.** A test that fails one run in three is a defect to fix now. Only a genuinely rare failure,
  one that takes many runs to observe, can wait, and it is tracked until it is fixed.
- **Coverage only goes up.** Coverage thresholds are raised over time and never lowered to make a red build green, and
  product code is never excluded to improve the number.
- **Cold review first.** Before a pull request opens, reviewers with no part in writing the change review it
  adversarially, and every finding is reproduced against a real engine before anyone acts on it. The author re-reads with
  the assumptions that produced the code; a fresh reader does not.
- **Work around engine bugs.** When an engine version has a defect that affects SchemaSmith's users, the default is a
  workaround gated to the affected versions. Only what cannot be worked around is documented, with the affected
  versions, the version that fixes it and what the user will see.
- **Four-engine parity.** A feature works on SQL Server, PostgreSQL, MySQL and MariaDB unless there is a real
  engine reason it cannot, and its tests run on each.

## The release hand walk

Automated suites test what someone thought to test. At every release, the product is also run end to end by hand,
through the paths a user takes:

- **Demos.** `--Validate` runs over every package under `Demos/`, and the demo stacks deploy against an image built from
  the release candidate.
- **Training labs.** The training labs that demonstrate changed behaviour are walked again on all four engines.
- **AI plugin.** The Claude Code plugin is walked on every engine: install, connect, extract, preview, a confirmed
  deployment, a drift check, and explaining a failed run.
- **Windows Authentication.** For a release that touches connection building, credential handling or authentication,
  a deployment is run against a real Windows SQL Server with `Target:IntegratedSecurity`. Linux CI containers cannot
  exercise Windows Authentication at all.

Anything that stalls, surprises or needs a workaround on a hand walk is treated as a defect and fixed, not smoothed over
in the demo or lab.

## Release integrity

A release can only be produced when every check in the release workflow's `REQUIRED_CHECKS` list has passed on the
release commit, or on an ancestor whose tree differs only in paths CI does not test. Windows binaries are
Authenticode-signed, every release publishes `SHA256SUMS` and a CycloneDX SBOM, and release archives and packages carry
a signed build-provenance attestation. The
details, and how to verify an asset yourself, are in [SECURITY-POSTURE.md](../../../SECURITY-POSTURE.md).
