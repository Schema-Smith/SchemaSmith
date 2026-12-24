#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Modern-band SQL Server sweep. Points the real integration suite at each modern SQL Server band in
# turn, using containers -- the bands where a Linux image exists.
#
# The rationale INVERTED in v2.7.0 and this header used to still claim the old one: CI then ran a
# single SQL Server leg, so 2017/2022/2025 were covered nowhere. CI now pins all four (see :42 below
# and continuous-integration.yml), so this sweep is a local pre-PR check against what CI will run,
# not the only place those bands are tested at all.
#
# DELIBERATELY SEPARATE FROM run-genuine-sweep.sh, and not folded into it:
#   run-genuine-sweep.sh is the PRE-PR gate. It takes minutes and must keep taking minutes, because the
#   failure mode that item exists to prevent is somebody SKIPPING it -- two 2017-vs-2016 defects reached
#   the v2.5.0 cut exactly that way. Bolting three full integration runs onto it would make it an
#   hours-long gate, and an hours-long gate before every PR gets skipped, which trades a known gap for
#   a worse one.
#   This script is the PRE-RELEASE breadth pass instead: run once per release, where hours are affordable.
#
# The bands are provisioned the way CI provisions its SQL Server: stock images ship NO full-text
# component, and every SQL Server fixture needs one. Without it each band failed 464/464 SchemaQuench
# tests in OneTimeSetUp with error 7609 -- a setup failure that reads exactly like a product failure.
# So each band installs mssql-server-fts, restarts, and provisions the semantic language statistics
# database before a single test runs. Any of those failing records the band as NOT RUN; none of them
# is allowed to degrade into a quiet pass.
#
# 2017 is deliberately still here. It was added because it caught a specific issue, and it can still
# be provisioned: 2017-latest is built on Ubuntu 18.04 (not 16.04), packages.microsoft.com still
# serves the 18.04/mssql-server-2017 list, and mssql-server-fts 14.0.3540.1 installs cleanly on it.
#
# Each band gets its own container and port so a leftover container from another band cannot silently
# answer for it -- the same failure shape as an all-skip reading as a pass.
set -u

# BAND_FILTER=<image:tag>,... runs a subset of the bands. SWEEP_TESTS=<file> runs chosen tests instead of the whole
# category: a line per test assembly, its built .dll, a tab and a test filter (scripts/run-changed-tests.sh writes it, and
# has built). Either is a partial run: it records nothing, so it may run on uncommitted changes.
PARTIAL="${BAND_FILTER:-}${SWEEP_TESTS:-}"
LOG_DIR="TestResults/modern-bands/$(date +%Y%m%d-%H%M%S)"
[ -z "${SWEEP_TESTS:-}" ] || LOG_DIR=$(dirname "$SWEEP_TESTS")

RECORD="docs/development/genuine-sweep-results.md"
SWEEP_SHA="$(git rev-parse --short HEAD)"
# The record names a commit, so the sweep runs only on a tree that is that commit.
if [ -n "$(git status --porcelain)" ]; then
  [ -n "$PARTIAL" ] || {
  echo "!! uncommitted changes: the record would name $SWEEP_SHA for a tree that is not it. Commit, then run the sweep again." >&2
  git status --short >&2
  exit 2
  }
fi
SWEEP_STARTED="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
SWEEP_ROWS=""
PASSWORD='SchemaSmith!Band2026'

# port:image -- covers every leg continuous-integration.yml runs for SQL Server, and is free to cover
# MORE. Local sweeps are a SUPERSET of CI, never a subset: CI's matrix is what we can afford on every
# push, this runs once per release. Same rule scripts/run-floor-sweep.sh follows for the other three
# engines -- keep both in sync when CI's legs move, and never by REMOVING a band here.
#
# It did not always. 2019 used to be excluded here because it was the ONLY SQL Server leg CI ran, so
# this sweep existed to cover what CI did not. v2.7.0 gave SQL Server a full matrix (2017, 2019, 2022
# and 2025, every one of them pinned) and that inverted the rationale without anyone updating this list, which
# left 2019 and latest as CI legs NO local sweep certified -- exactly the hole the floor sweep exists
# to close for MySQL and PostgreSQL. Release prep should fail here rather than on merge.
#
# NO FLOATING BAND. `latest` and `2025-latest` resolve to the same digest, so running both is one
# ~1.5 GB boot and one full suite spent twice for a single result. Whether the ceiling has MOVED is a
# comparison, not a test run, and continuous-integration.yml's ceiling ratchet already makes it --
# including that the declared ceiling has a pinned leg. When it fires, add the band here.
#
# The bands ARE CI's legs, read from continuous-integration.yml by scripts/ci_matrix.py: the image CI pins and the
# server collation it sets (2025 runs case-sensitive). They were once `-latest` tags at the default collation, which
# tested images and a collation no CI leg ran. Each band is port|image|collation.
TEST_USER='TestUser'
# The test login's password: the deploy below signs in as TestUser with it.
TEST_PASSWORD="$PASSWORD"
. scripts/ci-steps-local.sh
. scripts/gate-ledger.sh
# scripts/run-changed-tests.sh has checked the marker before it built.
[ -n "${SWEEP_TESTS:-}" ] || gate_require_pretest || exit 1
py=$(find_python) || exit 1
if ! ci_legs=$("$py" scripts/ci_matrix.py sqlserver); then
  echo "FAIL: could not read CI's SQL Server legs."; exit 1
fi
BANDS=""
port=14340
while IFS=$'\t' read -r img tag collation; do
  case ",${BAND_FILTER:-$img:$tag}," in *",$img:$tag,"*) BANDS="$BANDS $port|$img:$tag|$collation" ;; esac
  port=$((port + 1))
done <<< "$ci_legs"

# A partial run certifies nothing, so it asks no registry.
if [ -z "$PARTIAL" ]; then
# The ceiling, as CI's engine-ceiling-ratchet asks it: if `latest` no longer resolves to the digest of the year
# engine-ceilings.json names, a new major has shipped and no band pins it. An unresolved digest is a failure too.
ceiling=$("$py" -c "import json; print(json.load(open('.github/engine-ceilings.json'))['sqlserver'])")
accept='application/vnd.docker.distribution.manifest.list.v2+json,application/vnd.oci.image.index.v1+json,application/vnd.docker.distribution.manifest.v2+json,application/vnd.oci.image.manifest.v1+json'
digest() { curl -sS --max-time 30 -I -H "Accept: $accept" "https://mcr.microsoft.com/v2/mssql/server/manifests/$1" | tr -d '\r' | grep -i '^docker-content-digest:' | awk '{print $2}'; }
latest_digest=$(digest latest); ceiling_digest=$(digest "$ceiling-latest")
if [ -z "$latest_digest" ] || [ -z "$ceiling_digest" ]; then
  echo "FAIL: could not resolve SQL Server's latest and $ceiling-latest digests from MCR."; exit 1
elif [ "$latest_digest" != "$ceiling_digest" ]; then
  echo "FAIL: SQL Server latest is no longer $ceiling-latest, so a new major has shipped. Pin it in continuous-integration.yml"
  echo "      (the bands follow) and release.yml's REQUIRED_CHECKS, then set sqlserver in .github/engine-ceilings.json."; exit 1
elif ! printf '%s\n' "$ci_legs" | cut -f2 | grep -q "^$ceiling-"; then
  echo "FAIL: the ceiling is $ceiling and no band runs a $ceiling image."; exit 1
fi
echo "SQL Server ceiling: latest = $ceiling-latest, and a band runs $ceiling."
fi

# Asked of every band before the first one: a name found taken hours in would cost the whole run.
if [ -z "${SWEEP_TESTS:-}" ]; then
  ss_names_free $(for band in $BANDS; do echo "ss-band-${band%%|*}"; done) || { echo "FAIL: nothing was run."; exit 1; }
fi
mkdir -p "$LOG_DIR"
trap ss_remove_own EXIT
# A sweep stopped part-way has certified nothing, so it writes no record: an interrupted band otherwise reads as
# whatever its partial log happened to contain.
trap 'echo; echo "Interrupted: no record written."; exit 130' INT TERM

# The SQL Server category runs in four integration assemblies; a band where fewer reported did not finish.
EXPECTED_ASSEMBLIES=4
REPORTED='^(Passed|Failed)!'
# Chosen tests may all skip themselves on one version; changed_tests.py fails a fixture that ran on no band.
[ -z "${SWEEP_TESTS:-}" ] || { EXPECTED_ASSEMBLIES=$(grep -c . "$SWEEP_TESTS"); REPORTED='^(Passed|Failed|Skipped)!'; }

run_tests() {
  if [ -z "${SWEEP_TESTS:-}" ]; then
    dotnet test SchemaSmith.sln --filter "Category=SqlServer" --results-directory "$LOG_DIR/$name" --logger "trx;LogFilePrefix=$name"
    return
  fi
  local dll tests rc=0
  while IFS=$'\t' read -r dll tests <&3; do
    dotnet test "$dll" --filter "Category=SqlServer&($tests)" --results-directory "$LOG_DIR" \
      --logger "trx;LogFileName=$name-$(basename "$dll").trx" || rc=1
  done 3< "$SWEEP_TESTS"
  return $rc
}

for band in $BANDS; do
  port="${band%%|*}"
  rest="${band#*|}"
  image="${rest%%|*}"
  collation="${rest#*|}"
  name="ss-band-$port"
  echo "===== band $image ($collation) on $port ====="

  if ! ss_names_free "$name"; then
    echo "  NOT RUN"
    SWEEP_ROWS="${SWEEP_ROWS}| $image @ $port | CONTAINER FAILED TO START | the name is taken |
"
    continue
  fi
  # SQL Server 2019 can size itself from the host, not the cap, and be killed for it: its own limit stays under the cap.
  if ! ss_require_images "$image" || ! docker run --pull never -d --name "$name" --label "$SS_RUN_LABEL" --memory 4g --memory-swap 4g -e MSSQL_MEMORY_LIMIT_MB=3072 -p "$port:1433" \
       -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$PASSWORD" -e "MSSQL_COLLATION=$collation" "$image" >/dev/null; then
    echo "  could not start $image -- recording as NOT RUN rather than skipping silently"
    SWEEP_ROWS="${SWEEP_ROWS}| $image @ $port | CONTAINER FAILED TO START | full SqlServer category |
"
    continue
  fi

  # Full-Text Search is NOT in the stock image, and the SQL Server fixtures require it -- without it
  # every SchemaQuench test dies in OneTimeSetUp with 7609 and the whole band reads as a product
  # failure. CI installs it explicitly; so must this. The product line is derived from the image's
  # Ubuntu release, exactly as demoserver.Dockerfile does it, with 18.04 -> 2017 added: 2017-latest is
  # built on 18.04 (not 16.04), and packages.microsoft.com still serves that list.
  echo "  installing full-text search"
  # At the engine's own build, as CI installs it: the fts package alone pulls the newest engine of the line.
  if ! bash scripts/ci-sqlserver-fts.sh "$name" >/dev/null 2>&1; then
    echo "  full-text install FAILED -- recording as NOT RUN rather than certifying without it"
    SWEEP_ROWS="${SWEEP_ROWS}| $image @ $port | FULL-TEXT INSTALL FAILED | full SqlServer category |
"
    ss_remove_own "$name"
    continue
  fi
  docker restart "$name" >/dev/null


  # sqlcmd moved between images: 2017 ships /opt/mssql-tools (no -C flag -- it predates the
  # mandatory-TLS client), while 2022+ ship /opt/mssql-tools18, which REQUIRES -C to trust the
  # self-signed cert. Hardcoding either one makes the other band report NEVER READY forever, a false
  # negative indistinguishable from a broken build. Detect rather than assume.
  # `docker exec "$name" test -x /opt/...` does NOT work from Git Bash, which is where this actually
  # gets run: MSYS rewrites a bare /opt/... argv entry into a Windows path before docker sees it, so the
  # test fails on 2022 and the script silently picks the 2017 tooling. Wrapping it in sh -c keeps the
  # path inside a string argument, which MSYS leaves alone. Verified both ways on both image generations.
  #
  # THE SAME REWRITE APPLIES TO EVERY container-side path below, not just this probe. It was
  # originally fixed here only, so $SQLCMD was still passed as a bare argv entry to the readiness
  # and version queries -- docker received "C:/Program Files/Git/opt/mssql-tools18/bin/sqlcmd",
  # every band reported NEVER READY, and the sweep exited 0 having run no tests at all. Keep every
  # container-side path inside an sh -c string.
  if docker exec "$name" sh -c 'test -x /opt/mssql-tools18/bin/sqlcmd' 2>/dev/null; then
    SQLCMD="/opt/mssql-tools18/bin/sqlcmd"; TLS="-C"
  else
    SQLCMD="/opt/mssql-tools/bin/sqlcmd"; TLS=""
  fi

  # Wait for the instance rather than sleeping a fixed amount: 2022 has markedly the slowest first boot
  # of the three (Demos/README.md), so any single sleep is either too short for it or wasted on the others.
  ready=0
  for _ in $(seq 1 60); do
    if docker exec "$name" sh -c \
         "$SQLCMD -S localhost -U sa -P '$PASSWORD' $TLS -Q 'SELECT 1'" >/dev/null 2>&1; then
      ready=1; break
    fi
    sleep 5
  done
  if [ "$ready" -ne 1 ]; then
    echo "  never became ready"
    SWEEP_ROWS="${SWEEP_ROWS}| $image @ $port | NEVER READY | full SqlServer category |
"
    ss_remove_own "$name"
    continue
  fi

  # STATISTICAL_SEMANTICS full-text columns cannot be created without this, so the tests covering them
  # would SKIP rather than fail -- and a test that only ever skips proves nothing, which is the exact
  # failure mode this whole sweep exists to catch. Same script CI uses.
  # Best-effort, deliberately NOT fatal. On the 2017 image this cannot succeed: mssql-server-fts ships
  # a semanticsdb.bak stamped 14.00.0700 while the engine is 14.00.3540, so the restore is refused with
  # Msg 3169 -- the backup shipped with the server cannot be restored into that server. Failing the band
  # for that would make 2017 permanently uncertifiable over a packaging artifact that is not ours, and
  # dropping 2017 is not an option: it is in the bands because it caught a specific issue.
  #
  # The trade is that a band can now pass having skipped a feature, which is the exact shape this sweep
  # exists to catch -- so the row is NOT allowed to read as a bare "Passed!". It carries the gap, and
  # the reason is captured rather than discarded (the first failure arrived with no explanation because
  # this went to /dev/null).
  SEMANTIC_NOTE=""
  if ! bash scripts/provision-semantic-db.sh "$name" sa "$PASSWORD" \
       > "$LOG_DIR/ss-band-$port-semantic.log" 2>&1; then
    SEMANTIC_NOTE=" + SEMANTIC COVERAGE SKIPPED (no semanticsdb)"
    echo "  semantic DB unavailable -- STATISTICAL_SEMANTICS will self-skip. Reason:"
    grep -E "^Msg|error|Error" "$LOG_DIR/ss-band-$port-semantic.log" | head -3 | sed "s/^/    /"
  fi


  version="$(docker exec "$name" sh -c \
      "$SQLCMD -S localhost -U sa -P '$PASSWORD' $TLS -h -1 -W -Q \"SET NOCOUNT ON; SELECT CONVERT(varchar(20), SERVERPROPERTY('ProductVersion'))\"" \
      2>/dev/null | tr -d '\r' | head -1)"
  echo "  ready: $version"

  # Last, because sa is gone afterwards: the tests log in as CI's do.
  if ! ci_sqlserver_setup "$name" "$PASSWORD" >/dev/null 2>&1; then
    echo "  CI's login rename failed -- recording as NOT RUN"
    SWEEP_ROWS="${SWEEP_ROWS}| $image @ $port | SETUP FAILED | full SqlServer category |
"
    ss_remove_own "$name"
    continue
  fi

  SmithySettings_SqlServer__Server=127.0.0.1 SmithySettings_SqlServer__Port=$port \
  SmithySettings_SqlServer__User="$TEST_USER" SmithySettings_SqlServer__Password="$PASSWORD" \
  run_tests 2>&1 \
    | tee "$LOG_DIR/ss-band-$port.log" | grep -E "^(Passed!|Failed!|No test)|^  Failed "
  # A fixture's one-time teardown error fails the run without counting as a failed test.
  band_rc=${PIPESTATUS[0]}

  # Every assembly, not just the first. `head -1` recorded whichever finished first, so a passing
  # Schema.IntegrationTests masked 464 failed SchemaQuench tests in the very same band -- and the row
  # then read "Passed!", which also starved the Failed! exit guard of anything to catch.
  # awk rather than bc: bc is not present in Git Bash, where this runs.
  band_totals="$(grep -E "$REPORTED" "$LOG_DIR/ss-band-$port.log" | awk '
    { for (i = 1; i <= NF; i++) {
        if ($i == "Failed:") f += $(i + 1);
        if ($i == "Passed:") p += $(i + 1);
      }
      n++ }
    END { printf "%d %d %d", f + 0, p + 0, n + 0 }')"
  band_failed="${band_totals%% *}"
  band_assemblies="${band_totals##* }"
  band_passed="$(printf "%s" "$band_totals" | cut -d" " -f2)"

  if [ -z "$band_totals" ] || [ "$band_assemblies" -eq 0 ]; then
    summary="NO RESULT"
  elif [ "$band_assemblies" -lt "$EXPECTED_ASSEMBLIES" ]; then
    summary="INCOMPLETE - only $band_assemblies of $EXPECTED_ASSEMBLIES assemblies finished ($band_failed failed, $band_passed passed)"
  elif [ "$band_failed" -gt 0 ] || [ "$band_rc" -ne 0 ]; then
    summary="Failed! - $band_failed failed, $band_passed passed across $band_assemblies assemblies (exit $band_rc)"
  else
    summary="Passed! - 0 failed, $band_passed passed across $band_assemblies assemblies"
  fi
  SWEEP_ROWS="${SWEEP_ROWS}| $image ($version) @ $port | ${summary:-NO RESULT}$SEMANTIC_NOTE | full SqlServer category, 0 failed |
"
  ss_remove_own "$name"
done

if [ -n "$PARTIAL" ]; then
  printf "\n%s" "$SWEEP_ROWS"
  echo "A partial run: nothing is recorded."
else
# Appended to the same record the pre-PR sweep writes, so one file answers "what was this commit
# actually exercised against" across both passes.
mkdir -p "$(dirname "$RECORD")"
{
  echo ""
  echo "## $SWEEP_STARTED - modern bands - commit $SWEEP_SHA"
  echo ""
  echo "| Target | Result | Expected |"
  echo "|---|---|---|"
  printf "%s" "$SWEEP_ROWS"
} >> "$RECORD"
echo
echo "Recorded in $RECORD for commit $SWEEP_SHA -- commit it alongside the release it certifies."
fi

echo "Logs and TRX files: $LOG_DIR"
# A band that never became ready, failed to start, or produced no result has NOT been swept, and the
# sweep must not report success for it. Exiting 0 on an all-NEVER-READY run is how a broken probe
# looked exactly like a clean pass -- the record said so plainly while the exit code said otherwise,
# and the exit code is what a caller (or a hook) actually reads.
if printf "%s" "$SWEEP_ROWS" | grep -qE "NEVER READY|CONTAINER FAILED TO START|FULL-TEXT INSTALL FAILED|SETUP FAILED|NO RESULT|INCOMPLETE|Failed!"; then
  echo "FAIL: at least one band did not run. The rows above are not a certification."
  exit 1
fi
if [ -z "$SWEEP_ROWS" ]; then
  echo "FAIL: no bands were attempted at all."
  exit 1
fi
echo "All bands ran."
