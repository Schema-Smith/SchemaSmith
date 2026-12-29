#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Version-FLOOR sweep (pre-PR gate). LOCAL-ONLY convenience: stands up the oldest supported engine of
# each family with CI-identical credentials, runs that engine's integration category against it, and
# reports.
#
# WHY THIS EXISTS. The demo containers everyone runs the gate against are all MODERN versions, so a green
# four-engine run says nothing about the supported floors. On 2026-09-02 four version-floor defects reached
# CI that way -- two of them killed kindling outright, so ZERO tests ran on MariaDB 10.2 and MySQL 5.7
# while the local gate reported 5,337 passing. It took six CI runs to land one PR. Every one of those
# defects reproduces here in under two minutes.
#
# READINESS PROBES MUST NOT ASSUME THE mysql* CLIENT NAMES. MariaDB 11.4 and later ship mariadb and
# mariadb-admin and no longer provide the mysql/mysqladmin aliases, so a probe hard-coded to mysqladmin
# reports "never became ready" against a server that is up and serving. Three MariaDB bands -- 11.4, 11.8
# and latest -- ran ZERO tests that way while the sweep looked like it had covered them and failed them.
# That is the same shape as the defect this whole script exists to catch: the harness agreeing with itself
# rather than with the engine.
#
# NOT the learn-* sandbox containers: those are training-lab servers with no TestUser, and pointing the
# suite at them fails with "Access denied" that looks like a product problem.
#
# THE BUG FAMILY THIS CATCHES: a version-specific catalog column, system variable, or SQL construct
# referenced where the engine cannot resolve it. On MySQL/MariaDB that resolution happens at CREATE
# PROCEDURE time, so a runtime version guard does NOT protect you -- the mention alone is fatal and takes
# the whole kindle down. The fix is to name it only inside a string literal and PREPARE/EXECUTE it.
#
# SCOPE CHANGED 2026-09-20: this now sweeps EVERY CI leg, not just the floors, and the reason is that a
# pull request no longer runs every leg. Since the matrix-shape change a PR runs floor + latest per engine
# while merge to main runs the full matrix, and the mitigation Paul accepted for that trade was explicit:
# *"We should be running everything locally before a PR anyway."* If this script still covered only the
# floors, that mitigation would be hollow for precisely the legs CI stopped running on a PR -- PostgreSQL
# 17/16/15/14/13, MySQL 8.4/8.0, MariaDB 11.8/11.4/10.6. Those are now here.
#
# RUNTIME IS HOURS, NOT MINUTES, and that is a deliberate trade rather than an oversight. The floors alone
# took ~25 minutes; the full set is roughly four times that. Run it before opening a PR, not on every
# commit. If that is too slow to actually get run, the honest fix is to shrink the merge matrix -- NOT to
# quietly stop covering what CI no longer covers on the PR, which is how the gap this closes was created.
#
# SQL Server is NOT here: its bands need full-text install and semantic-DB provisioning, which
# scripts/run-modern-band-sweep.sh already does for 2017/2022/2025. The two together cover the matrix.
#
# Versions cover continuous-integration.yml's matrices, and the sweep refuses to start when a CI leg has no band
# (scripts/ci_matrix.py reads them from the workflow). Each band is set up by CI's own setup script. Nothing
# floats in either place -- see :64 below, and continuous-integration.yml's own "No test leg floats any
# more". A floating band was the old tripwire for an engine release breaking us; the ceiling sweep is
# what covers that now, deliberately, because a float makes every run a different test.
set -u

TEST_USER='TestUser'
TEST_PASSWORD='aCa2d805-41E5@40c4!98e7#92F93zzxo176'
# CI's setup steps, run through CI's clients.
. scripts/ci-steps-local.sh
# All four, as CI's floor legs run them. Schema.IntegrationTests alone catches a kindle that dies, but the
# PR #392 family (MySQL 5.7 parenthesized DEFAULT, SRS_ID, comment escaping) only fails in the tool suites.
PROJS=(
  'Schema/Schema.IntegrationTests/Schema.IntegrationTests.csproj'
  'SchemaQuench/SchemaQuench.IntegrationTests/SchemaQuench.IntegrationTests.csproj'
  'SchemaTongs/SchemaTongs.IntegrationTests/SchemaTongs.IntegrationTests.csproj'
  'DataTongs/DataTongs.IntegrationTests/DataTongs.IntegrationTests.csproj'
)
# FLOOR_PROJECTS=SchemaTongs.IntegrationTests,... runs only those projects, for a question about one of them.
if [ -n "${FLOOR_PROJECTS:-}" ]; then
  chosen=()
  for want in ${FLOOR_PROJECTS//,/ }; do
    found=0
    for proj in "${PROJS[@]}"; do [ "$(basename "$proj" .csproj)" != "$want" ] || { chosen+=("$proj"); found=1; }; done
    [ "$found" = "1" ] || { echo "FAIL: FLOOR_PROJECTS names $want, which is none of: $(for p in "${PROJS[@]}"; do basename "$p" .csproj; done | xargs)"; exit 1; }
  done
  PROJS=("${chosen[@]}")
fi
KEEP=${KEEP_CONTAINERS:-0}
. scripts/gate-ledger.sh
# SWEEP_TESTS=<file> runs chosen tests instead of the whole suites: a line per test assembly, its built .dll, a tab and a
# test filter. scripts/run-changed-tests.sh writes it, and has checked the pre-test marker and built. Such a run records
# nothing and keeps its results beside the file.
if [ -n "${SWEEP_TESTS:-}" ]; then
  mapfile -t PROJS < "$SWEEP_TESTS"
else
  gate_require_pretest || exit 1
fi
# Chosen tests may all skip themselves on one version; changed_tests.py fails a fixture that ran on no band.
GOOD='^Passed!'
[ -z "${SWEEP_TESTS:-}" ] || GOOD='^(Passed|Skipped)!'
FAILED=0
RAN=0

# name:image:host-port:category -- every leg continuous-integration.yml runs on merge to main, floors
# first so the fastest-failing and highest-signal bands report before the long tail.
#
# EVERY BAND IS AN EXPLICIT MAJOR -- no floating `latest` band. Running `latest` as its own band tests
# whatever the vendor shipped this morning and records a result nobody can reproduce, and when it
# happens to resolve to a major already pinned here it is simply the same run twice. What actually
# needs checking is that the pinned set REACHES the ceiling, which is an assertion, not a test run:
# assert_latest_is_covered() below resolves each engine's `latest` and fails the sweep if its major
# is missing from the list. When an engine ratchets, that assertion is what tells you to add a band.
#
# LOCAL COVERS MORE THAN CI, NEVER LESS. CI minutes are spent on every push, so its matrix is what we
# can afford continuously; this sweep runs once per release and can afford the bands CI cannot. The
# middle of each range is the part a ceiling band never reaches: the ceiling tests only the TOP, and
# assert_latest_is_covered() ratchets it upward as each engine ships a major. MySQL 9.7 and MariaDB 12.3
# are the LTS releases in those gaps; both are pinned here and, from 2.8, as CI legs on merge to main.
FLOORS=(
  "floor-mariadb-102:mariadb:10.2:13402:MariaDb"
  # The 10.2 tag resolves to 10.2.44. 10.2.13 is the floor (JSON arrives at 10.2.7, builds no string holding a backtick
  # until 10.2.9, and delivers data correctly from 10.2.13); 10.2.21 is the last patch before the CHECK gate at 10.2.22.
  # Neither runs in CI.
  "floor-mariadb-10213:mariadb:10.2.13:13429:MariaDb"
  "band-mariadb-10221:mariadb:10.2.21:13421:MariaDb"
  "floor-mysql-57:mysql:5.7:13457:MySQL"
  # The supported floor patches, and a band at every patch-level gate the floor now sits below: 8.0.12 (INSTANT,
  # geometry indexes become SPATIAL), 8.0.13 (functional index, DEFAULT expression, the JSON_TABLE integer wrap), 8.0.14
  # (a foreign key's referenced column keeps its case), 8.0.16 (CHECK), 8.0.17 (multi-valued), 8.0.23 (invisible
  # column); 5.7.21 is the last patch before JSON_ARRAYAGG. The 5.7 and 8.0 tags resolve to each line's newest.
  "floor-mysql-5716:mysql:5.7.16:13416:MySQL"
  "band-mysql-5721:mysql:5.7.21:13432:MySQL"
  "floor-mysql-8011:mysql:8.0.11:13411:MySQL"
  "band-mysql-8012:mysql:8.0.12:13433:MySQL"
  "band-mysql-8015:mysql:8.0.15:13415:MySQL"
  "band-mysql-8022:mysql:8.0.22:13434:MySQL"
  "floor-postgres-12:postgres:12:15412:PostgreSQL"
  # System versioning without the 10.5 SYSTEM_TIME partitioning forms (STARTS, the interval count) and without AUTO:
  # the only band whose downgrades for them are not empty, and no CI leg runs it.
  "band-mariadb-104:mariadb:10.4:13404:MariaDb"
  "band-mariadb-106:mariadb:10.6:13406:MariaDb"
  # A patch with the JSON_TABLE bugs SchemaSmith routes around (MDEV-25875 before 10.6.9, MDEV-27412 before 10.6.20):
  # every other leg is past them, so this is the only one that runs the workaround against the engine that needs it.
  "band-mariadb-1068:mariadb:10.6.8:13468:MariaDb"
  "band-mariadb-114:mariadb:11.4:13414:MariaDb"
  "band-mariadb-118:mariadb:11.8:13418:MariaDb"
  "band-mariadb-123:mariadb:12.3:13412:MariaDb"
  "band-mariadb-13:mariadb:13:13413:MariaDb"
  # MariaDB's minors are feature releases, so each 13 minor is pinned too: the bare 13 tag above follows CI's
  # leg, which is at 13.1 today and moves to the next minor at its GA.
  "band-mariadb-130:mariadb:13.0:13430:MariaDb"
  "band-mariadb-131:mariadb:13.1:13431:MariaDb"
  "band-mysql-80:mysql:8.0:13480:MySQL"
  "band-mysql-84:mysql:8.4:13484:MySQL"
  "band-mysql-97:mysql:9.7:13409:MySQL"
  "band-mysql-26:mysql:26:13426:MySQL"
  "band-postgres-13:postgres:13:15413:PostgreSQL"
  "band-postgres-14:postgres:14:15414:PostgreSQL"
  "band-postgres-15:postgres:15:15415:PostgreSQL"
  "band-postgres-16:postgres:16:15416:PostgreSQL"
  "band-postgres-17:postgres:17:15417:PostgreSQL"
  "band-postgres-18:postgres:18:15418:PostgreSQL"
  "band-postgres-19:postgres:19:15419:PostgreSQL"
)

cleanup() {
  [ "$KEEP" = "1" ] && { echo "KEEP_CONTAINERS=1 -- leaving floor containers up"; return; }
  ss_remove_own
}
trap cleanup EXIT
TRX_DIR="TestResults/floor/$(date +%Y%m%d-%H%M%S)"
[ -z "${SWEEP_TESTS:-}" ] || TRX_DIR=$(dirname "$SWEEP_TESTS")

# Assert the pinned set REACHES the ceiling, rather than spending a band on `latest`. Resolving it is
# a version query, not a test run: if `latest` has moved to a major nothing here pins, that is the
# finding, and the answer is to add a band -- not to let a floating band quietly test it once and
# record a result nobody can reproduce.
assert_latest_is_covered() {
  local img="$1" ver major
  # The registry's latest, not a local copy: the scripts pull nothing, so a local copy can be older than the ceiling.
  # This read of the registry's manifest and image config is the sweep's only network step; no layer is fetched, and
  # every band below runs its local image with --pull never.
  ver=$(ss_registry_version "$img:latest")
  if [ -z "$ver" ]; then
    echo "  !! could not ask the registry which $img:latest it serves, so the ceiling is unknown -- a FAILURE."
    echo "     Check this machine reaches Docker Hub (docker buildx imagetools inspect $img:latest) and run the sweep"
    echo "     again; there is no switch to skip the check."
    FAILED=1; return
  fi
  major="${ver%%.*}"
  minor=$(echo "$ver" | cut -d. -f2)
  # MySQL and PostgreSQL pin whole majors (26, 18): a band matching the bare major or major.minor covers it. MariaDB's
  # minors are feature releases (13.1 adds DDL 13.0 lacks), so its latest must be pinned by major.minor exactly --
  # otherwise the bare-major band rolls 13.0 -> 13.1 at GA and 13.0 loses coverage with no signal.
  if [ "$img" = mariadb ]; then
    pattern=":$img:$major\.$minor:"; wanted="$major.$minor"
  else
    pattern=":$img:($major|$major\.[0-9]+):"; wanted="$major"
  fi
  if printf '%s\n' "${FLOORS[@]}" | grep -qE "$pattern"; then
    echo "  $img:latest = $ver -- covered by a pinned band"
  else
    echo "  !! $img:latest = $ver and NO band pins $wanted."
    echo "     The ceiling moved. Add \"band-$img-${wanted//./}:$img:$wanted:<port>:<category>\" to FLOORS,"
    echo "     and, for a new major, a matching leg to continuous-integration.yml + release.yml REQUIRED_CHECKS."
    FAILED=1
  fi
}

# <name> <image:tag> : whether FLOOR_FILTER, and FLOOR_RESUME's bands passed before, leave this band in.
band_chosen() { case "$done_before" in *" $1 "*) return 1 ;; esac; [ -z "${FLOOR_FILTER:-}" ] || printf '%s' ",$FLOOR_FILTER," | grep -qF -e ",$1," -e ",$2,"; }

# A band counts toward the gate when all of its projects passed on the inputs the run started with.
all_bands() { for f in "${FLOORS[@]}"; do printf '%s\n' "${f%%:*}"; done; }
inputs=""
if [ -z "${SWEEP_TESTS:-}${FLOOR_PROJECTS:-}" ]; then inputs=$(gate_py inputs floor) || exit 1; fi
done_before=" "
if [ "${FLOOR_RESUME:-0}" = "1" ]; then
  [ -n "$inputs" ] || { echo "FAIL: FLOOR_RESUME is for whole bands, not chosen projects or tests."; exit 1; }
  open=" $(gate_py bands-open floor $(all_bands) | tr '\n' ' ')" || exit 1
  for name in $(all_bands); do case "$open" in *" $name "*) ;; *) done_before="$done_before$name " ;; esac; done
  echo "Passed before on these inputs, not run again:${done_before% }"
fi

echo "===== Version-floor sweep ====="
# Asked of every band before the first one: a name found taken hours in would cost the whole run.
names=()
for f in "${FLOORS[@]}"; do
  IFS=':' read -r name image tag _ <<< "$f"
  band_chosen "$name" "$image:$tag" && names+=("$name")
done
[ -n "${SWEEP_TESTS:-}" ] || ss_names_free ${names[@]+"${names[@]}"} || { echo "FAIL: nothing was run."; exit 1; }
py=$(find_python) || exit 1
# What follows, up to the bands, is for a run that certifies the bands. Chosen tests certify nothing.
if [ -z "${SWEEP_TESTS:-}" ]; then
echo "--- ceiling check: is each engine's latest covered by a pinned band? ---"
for img in mysql mariadb postgres; do assert_latest_is_covered "$img"; done
# Every leg CI runs on a merge to main, read from the workflow rather than from a copy kept in sync by hand.
echo "--- CI check: does a band cover every leg main runs? ---"
for engine in mysql mariadb postgres; do
  legs=$("$py" scripts/ci_matrix.py "$engine" 2>&1) || { echo "  !! $legs"; FAILED=1; continue; }
  while IFS=$'\t' read -r img tag _; do
    if printf '%s\n' "${FLOORS[@]}" | grep -q ":$img:$tag:"; then
      echo "  $img:$tag -- covered"
    else
      echo "  !! CI runs $img:$tag and no band does. Add it to FLOORS."
      FAILED=1
    fi
  done <<< "$legs"
done
[ "$FAILED" = "0" ] || { echo "FAIL: the bands do not cover CI."; exit 1; }
# Debug, as CI builds and tests it.
echo "Building Debug once so every leg runs --no-build..."
if ! dotnet build SchemaSmith.sln -c Debug -v q --nologo >/dev/null 2>&1; then
  echo "FAIL: Debug build failed. Fix that first -- the legs below would all fail for the same reason."
  exit 1
fi
fi

# FLOOR_FILTER runs a SUBSET by band name or image:tag, comma-separated:
#   FLOOR_FILTER=band-mysql-97,mariadb:12.3 bash scripts/run-floor-sweep.sh
# For re-running the bands a change actually affects instead of the whole list. The full sweep is
# still what certifies a release -- this exists so that "I added two bands" does not mean re-running
# sixteen that already passed on the same commit.
# FLOOR_RESUME=1 leaves out the bands that have passed on the same inputs, in an earlier or a stopped run, so a sweep can
# also be made of filtered runs: the gate is recorded by the run after which every band has passed.
# Each band's result, with its times, goes to bands.txt as the band ends, so a stopped sweep leaves what it knows.
# A project that fails names its band RED at once, and the last line names every red band: search for RED, nothing else.
RED=0; red_bands=""; band=""
end_band() {
  [ -n "$band" ] || return 0
  local result=green
  [ "$FAILED" = "0" ] || { result=RED; RED=1; red_bands="$red_bands $band"; }
  mkdir -p "$TRX_DIR"
  echo "$band: $result, $band_started to $(date '+%m-%d %H:%M:%S')" | tee -a "$TRX_DIR/bands.txt" | sed 's/^/  /'
  [ "$result" != "green" ] || [ -z "$inputs" ] || gate_py band-pass floor "$band_name" "$inputs"
  band=""; FAILED=0
}
for f in "${FLOORS[@]}"; do
  IFS=':' read -r name image tag port category <<< "$f"
  band_chosen "$name" "$image:$tag" || continue
  end_band
  band="$image:$tag"; band_name=$name; band_started=$(date '+%m-%d %H:%M:%S')
  RAN=$((RAN + 1))
  echo ""
  echo "--- $image:$tag  (port $port, category $category), started $band_started ---"
  ss_names_free "$name" || { FAILED=1; echo "  NOT RUN"; continue; }
  ss_require_images "$image:$tag" || { FAILED=1; echo "  NOT RUN"; continue; }

  # MySQL 8.0 and later outgrow 2 GB over the whole SchemaQuench suite: 8.0 latest is OOM-killed partway through the
  # next project, which then fails every test on a lost connection, and 8.0.22 stalls at the cap until kindling times
  # out. PostgreSQL at every version loses a backend to the same cap during SchemaQuench, and the server's recovery
  # fails whatever is connected at the time. Measured under an 8 GB cap, SchemaQuench now peaks at 4.2 to 4.9 GB on PostgreSQL
  # 12 to 14 and 4.5 to 4.6 GB on MySQL 8.4 and 9.7 (page cache included; MySQL holds 3.3 GB resident), then levels off.
  # MariaDB and MySQL 5.7 outgrow 2 GB too: mariadb:10.2 was OOM-killed at 2 GB during the third project (SchemaTongs,
  # after Schema and 1 h 12 m of SchemaQuench on the same server), and 60 SchemaTongs tests then failed on the lost
  # server; a fresh 10.2 peaked at 1.39 GB during the first project alone.
  # Every MySQL and MariaDB band now gets 10 GB. Running only the test classes added in 2026.12.0, MySQL 8.4 and 26 reached
  # 3.5 to 3.6 GB, MariaDB 13.0 3.22 GB of its 4 GB and MySQL 5.7 2.06 GB. On 26 that memory is mysqld's own resident memory
  # (2.88 GB after SchemaQuench), not page cache, and no cache is near its limit (1,160 of 4,000 open tables, 102 of
  # 2,000 definitions); it grows with how many tables the suite opens (3,462 to 77,393 during SchemaQuench), so no setting
  # bounds it short of the full suite. The bands run one at a time. PostgreSQL stays at 6 GB: it returns to under 0.2 GB
  # after each project.
  MEM=10g
  case "$image" in postgres) MEM=6g ;; esac

  if [ "$image" = "postgres" ]; then
    docker run --pull never -d --name "$name" --label "$SS_RUN_LABEL" --memory $MEM --memory-swap $MEM \
      -e POSTGRES_USER="$TEST_USER" -e POSTGRES_PASSWORD="$TEST_PASSWORD" -e POSTGRES_DB=TestMain \
      -p "$port:5432" "$image:$tag" >/dev/null
  else
    docker run --pull never -d --name "$name" --label "$SS_RUN_LABEL" --memory $MEM --memory-swap $MEM \
      -e MYSQL_ROOT_PASSWORD="$TEST_PASSWORD" -e MYSQL_USER="$TEST_USER" \
      -e MYSQL_PASSWORD="$TEST_PASSWORD" -e MYSQL_DATABASE=TestMain \
      -p "$port:3306" "$image:$tag" >/dev/null
  fi

  # Wait for readiness rather than sleeping a guessed interval -- 5.7 and 10.2 differ by ~20s.
  echo -n "  waiting for readiness"
  ready=0
  for _ in $(seq 1 60); do
    if [ "$image" = "postgres" ]; then
      docker exec "$name" pg_isready -U "$TEST_USER" -d TestMain >/dev/null 2>&1 && ready=1 && break
    else
      # The mysql:8.0.11 image ships no mysqladmin; the plain client over TCP answers the same question there.
      docker exec "$name" sh -c "if command -v mariadb-admin >/dev/null; then mariadb-admin ping -h 127.0.0.1 -u root -p'$TEST_PASSWORD'; elif command -v mysqladmin >/dev/null; then mysqladmin ping -h 127.0.0.1 -u root -p'$TEST_PASSWORD'; else mysql -h 127.0.0.1 -u root -p'$TEST_PASSWORD' -e 'SELECT 1'; fi" >/dev/null 2>&1 && ready=1 && break
    fi
    echo -n "."; sleep 2
  done
  echo ""
  if [ "$ready" != "1" ]; then
    echo "  FAIL: $name never became ready."
    FAILED=1; continue
  fi

  # CI's own setup step for the engine, through CI's client. It used to be a copy run inside the server container
  # with its errors discarded, so a grant CI could not make passed here.
  if [ "$image" = "postgres" ]; then
    setup_out=$(ci_postgres_setup "$name" "$port" 2>&1)
  else
    setup_out=$(ci_mysql_family_setup bridge host.docker.internal "$port" "$image:$tag" 2>&1)
  fi
  if [ $? -ne 0 ]; then
    echo "  FAIL: CI's setup step failed on $name -- NOT RUN"
    echo "$setup_out" | tail -3 | sed 's/^/    /'
    FAILED=1
    [ "$KEEP" != "1" ] && ss_remove_own "$name"
    continue
  fi

  # MySQL 5.7's TLS handshake is incompatible with the modern connector's negotiation on the stock image
  # (SSL Authentication Error / corrupted frame). CI disables SSL for that leg only; mirror it.
  SSL_ENV=""
  case "$image:$tag" in mysql:5.7*) SSL_ENV="SmithySettings_MySQL__ConnectionProperties__SslMode=None" ;; esac

  case "$category" in
    MariaDb)    PORT_ENV="SmithySettings_MariaDB__Port=$port" ;;
    MySQL)      PORT_ENV="SmithySettings_MySQL__Port=$port" ;;
    PostgreSQL) PORT_ENV="SmithySettings_PostgreSQL__Port=$port" ;;
  esac

  for proj in "${PROJS[@]}"; do
    tests="TestCategory=$category"
    build=(-c Debug --no-build)
    if [ -n "${SWEEP_TESTS:-}" ]; then
      tests="$tests&(${proj#*$'\t'})"; proj=${proj%%$'\t'*}
      build=()
    fi
    # A TRX per band and project, so a passing band's counts and durations can be read afterwards too.
    out=$(env $PORT_ENV $SSL_ENV dotnet test "$proj" "${build[@]}" \
            --filter "$tests" \
            --results-directory "$TRX_DIR" --logger "trx;LogFileName=${name}-$(basename "$proj" .csproj).trx" \
            -- RunConfiguration.TreatNoTestsAsError=true 2>&1)
    rc=$?
    [ -z "${SWEEP_TESTS:-}" ] || echo "$out"
    summary=$(echo "$out" | grep -aE '^(Passed|Failed|Skipped)!' | tail -1)

    # A missing summary is a failure, not a pass: a filter that selects nothing prints no "Passed!" line.
    # So is a non-zero exit under a "Passed!" summary: a fixture's one-time teardown error is not counted as a
    # test failure, but it fails the run, and CI reads the exit code.
    if [ "$rc" -eq 0 ] && echo "$summary" | grep -qE "$GOOD"; then
      echo "  $(basename "$proj" .csproj): $summary"
    else
      FAILED=1
      echo "  $(basename "$proj" .csproj): ${summary:-NO RESULT} (exit $rc)"
      echo "  $band: RED so far, by $(basename "$proj" .csproj)"
      echo "$out" | "$py" -B scripts/suite_processes.py summary --failures-only | head -24 | sed 's/^/    /'
      echo "$out" | grep -aE 'Error occurred while kindling|Unknown column|Unknown system variable|error in your SQL syntax|SetUp failed' | head -8 | sed 's/^/    /'
      # The full output, so a failure that does not reproduce alone still has its message.
      faillog="$TRX_DIR/${name}-$(basename "$proj" .csproj).log"
      [ -n "${SWEEP_TESTS:-}" ] || { mkdir -p "$TRX_DIR" && echo "$out" > "$faillog" && echo "    full output: $faillog"; }
    fi
    if [ "$(docker inspect -f '{{.State.OOMKilled}}' "$name" 2>/dev/null)" = "true" ]; then
      echo "  FAIL: $name was killed for running out of memory ($MEM) -- failures from here on are the lost server."
      FAILED=1
      break
    fi
  done

  # Release the band before starting the next one. The cleanup trap still catches everything on exit;
  # this is about not holding sixteen engines resident at once.
  if [ "$KEEP" != "1" ]; then
    ss_remove_own "$name"
  fi
done
end_band
FAILED=$RED

echo ""
[ $RAN -gt 0 ] || [ "$done_before" != " " ] || { echo "FAIL: FLOOR_FILTER=${FLOOR_FILTER:-} names no band, so nothing ran."; exit 1; }
echo "TRX results: $TRX_DIR"
if [ -n "${SWEEP_TESTS:-}" ]; then
  echo "Chosen tests only: no gate pass is recorded."
  exit $FAILED
fi
left=$(all_bands | xargs)
[ -z "$inputs" ] || left=$(gate_py bands-open floor $left | xargs)
if [ "$FAILED" = "0" ] && [ -n "$left" ]; then
  echo "PASS for the bands run. The gate is not recorded: no pass on these inputs for $left."
elif [ "$FAILED" = "0" ]; then
  echo "PASS: every version floor is green."
  echo "Run scripts/check-sweep-record.sh and the pre-push lint too -- this covers only the engine floors."
else
  echo "FAIL: RED:$red_bands. Fix before pushing; a CI round-trip costs a full three-engine matrix."
fi
[ "$FAILED" = "0" ] && [ -z "$left" ] && gate_record floor
exit $FAILED
