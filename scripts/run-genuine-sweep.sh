#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Genuine-binary version sweep (pre-PR gate). LOCAL-ONLY: needs the four on-demand old SQL Server
# instances (C:\temp\sqlserver-oldbinaries\start-oldsql.ps1). CI has no genuine old binary.
#
# TWO DIFFERENT WIRINGS (1 and 2 below) -- do not merge them:
#  1. Schema.IntegrationTests/GenuineOldBinary reads SmithySettings_SqlServer__* , so it must be
#     pointed at each old instance in turn. The folder now holds TWO fixture families with opposite
#     version predicates, so every instance both passes and skips some -- read the counts, not the
#     presence of skips:
#       * OldBinaryXml* prove the pre-2016 CREATE-time binding. They self-Ignore at 2016+, so they
#         run on 14330/14331/14332 and skip on 14333.
#       * Sql2016TemporalRetentionGateTests proves the 2016-only band where the JSON/STRING_AGG and
#         2017-catalog-column gates cross. It runs ONLY on major 13, so it skips on 14330/14331/14332
#         and runs on 14333. 14333 used to skip everything, which is exactly how two 2017-vs-2016
#         defects lived there unseen; an all-skip result on 14333 now means something is wrong.
#       * ExpressionChurnAcrossVersionsTests (#242) runs on EVERY instance: three tests measuring that the
#         expression surfaces stay put and that a real compatibility-level upgrade re-baselines. Its upgrade
#         test skips on 14330 only, because 2008 R2's default compatibility level is already 100.
#       * OldBinarySpatialIndexTests runs its deploy-and-converge test on EVERY instance; its refusal test
#         runs only below 2012 (14330), where the AUTO_GRID tessellations do not exist.
#       * OldBinaryLedgerDegradeTests runs on EVERY instance: all four are below 2022.
#       * OldBinaryStatementTests runs its six tests on EVERY instance: the statements a deploy runs after the first
#         apply (an existing table changed or rebuilt, the destructive-change gate, the index-only ingest, a set-aside foreign key)
#         and the two lock statements sent from C#.
#       * OldBinaryKeyPreCheckTests runs its four tests on EVERY instance: the check before a column change refuses a
#         change that stored values or a foreign key's other side would break, before anything changes, and a column
#         changed under its keys and indexes has all of them afterwards.
#       * OldBinaryDeliveryTests runs on EVERY instance: the XML delivery script and its code-page refusal.
#     Expected shape: 28 passed / 6 skipped on 14330-14332, 27 passed / 7 skipped on 14333.
#     SchemaTongs.IntegrationTests/GenuineOldBinary is wired the same way: one extraction of every object type.
#  2. SchemaQuench's GenuineSql2008EmitGuardCert HARDCODES 127.0.0.1,14330 for its own work, but it
#     lives in the SqlServer namespace whose [SetUpFixture] provisions Always Encrypted keys. Point
#     the env vars at an old instance and that setup dies with "SQL Server instance in use does not
#     support column encryption" -- which looks like three product failures and is not. Run it with
#     the DEFAULT settings so the SetUpFixture reaches the modern container.
set -u

# The sweep is local-only and manual, which is exactly how it gets skipped -- and skipping it, not a gap
# in what it covers, is how two 2017-vs-2016 defects reached the v2.5.0 cut. Every run writes a record so
# "was this run, against what, with what result" is answerable from the repository months later rather
# than from somebody's memory of a terminal.
RECORD="docs/development/genuine-sweep-results.md"
SWEEP_SHA="$(git rev-parse --short HEAD)"
# The record names a commit, so the sweep runs only on a tree that is that commit.
if [ -n "$(git status --porcelain)" ]; then
  echo "!! uncommitted changes: the record would name $SWEEP_SHA for a tree that is not it. Commit, then run the sweep again." >&2
  git status --short >&2
  exit 2
fi
SWEEP_STARTED="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
SWEEP_ROWS=""
FAILED=""

# Port -> version, so the RECORD names what was certified rather than a number nobody can decode a
# year later. These four are the whole no-container range: MCR publishes no SQL Server image older
# than 2017, so majors 10 through 13 can ONLY be covered by a real local install. That is also why
# this sweep cannot move into CI -- it is not a preference, there is no image to run.
version_for() {
  case "$1" in
    14330) echo "2008 R2 (major 10)" ;;
    14331) echo "2012 (major 11)" ;;
    14332) echo "2014 (major 12)" ;;
    14333) echo "2016 (major 13)" ;;
    *)     echo "unknown instance" ;;
  esac
}

echo "===== 1. GenuineOldBinary (Schema, then SchemaTongs), per instance ====="
for port in 14330 14331 14332 14333; do
  echo "--- instance $port -- SQL Server $(version_for "$port")"
  SmithySettings_SqlServer__Server=127.0.0.1 SmithySettings_SqlServer__Port=$port \
  SmithySettings_SqlServer__User=sa SmithySettings_SqlServer__Password='SchemaSmith!Old2026' \
  dotnet test Schema/Schema.IntegrationTests/Schema.IntegrationTests.csproj --no-build \
    --filter "FullyQualifiedName~GenuineOldBinary" 2>&1 | tee "/tmp/ss-sweep-$port.log" \
    | grep -E "^(Passed!|Failed!|No test)|^  (Failed|Skipped) "
  rc=${PIPESTATUS[0]}
  summary="$(grep -E "^(Passed!|Failed!)" "/tmp/ss-sweep-$port.log" | head -1 | sed "s/ - Duration.*//")"
  # A fixture's one-time teardown error fails the run under a "Passed!" summary; the record must show it.
  [ "$rc" -ne 0 ] && summary="FAILED (exit $rc): ${summary:-NO RESULT}"
  expected="28 passed / 6 skipped"; [ "$port" = "14333" ] && expected="27 passed / 7 skipped"
  # Only the counts above are a pass: a failed test, a run that selected nothing and a test that stopped running all miss them.
  case "$rc:$summary" in
    "0:Passed!"*" Failed: "*" 0, Passed: "*" ${expected%% *}, Skipped: "*" $(echo "$expected" | awk '{print $4}'), Total: "*) ;;
    *) FAILED="${FAILED}  $port: ${summary:-NO RESULT} -- expected $expected
" ;;
  esac
  SWEEP_ROWS="${SWEEP_ROWS}| SQL Server $(version_for "$port") @ $port | ${summary:-NO RESULT} | $expected |
"

  SmithySettings_SqlServer__Server=127.0.0.1 SmithySettings_SqlServer__Port=$port \
  SmithySettings_SqlServer__User=sa SmithySettings_SqlServer__Password='SchemaSmith!Old2026' \
  dotnet test SchemaTongs/SchemaTongs.IntegrationTests/SchemaTongs.IntegrationTests.csproj --no-build \
    --filter "FullyQualifiedName~GenuineOldBinary" 2>&1 | tee "/tmp/ss-sweep-tongs-$port.log" \
    | grep -E "^(Passed!|Failed!|No test)|^  (Failed|Skipped) "
  rc=${PIPESTATUS[0]}
  summary="$(grep -E "^(Passed!|Failed!)" "/tmp/ss-sweep-tongs-$port.log" | head -1 | sed "s/ - Duration.*//")"
  [ "$rc" -ne 0 ] && summary="FAILED (exit $rc): ${summary:-NO RESULT}"
  case "$rc:$summary" in
    "0:Passed!"*" Failed: "*" 0, Passed: "*" 1, Skipped: "*" 0, Total: "*) ;;
    *) FAILED="${FAILED}  $port SchemaTongs extraction: ${summary:-NO RESULT} -- expected 1 passed / 0 skipped
" ;;
  esac
  SWEEP_ROWS="${SWEEP_ROWS}| SchemaTongs extraction, SQL Server $(version_for "$port") @ $port | ${summary:-NO RESULT} | 1 passed / 0 skipped |
"
done
echo "===== 2. 2008 emit-guard cert (default settings; fixture reaches 14330 itself) ====="
dotnet test SchemaQuench/SchemaQuench.IntegrationTests/SchemaQuench.IntegrationTests.csproj --no-build \
  --filter "FullyQualifiedName~GenuineSql2008EmitGuardCert" 2>&1 | tee /tmp/ss-sweep-cert.log | grep -E "^(Passed!|Failed!)|^  Failed "
rc=${PIPESTATUS[0]}
summary="$(grep -E "^(Passed!|Failed!)" /tmp/ss-sweep-cert.log | head -1)"
case "$rc:$summary" in
  "0:Passed!"*) ;;
  *) FAILED="${FAILED}  emit-guard cert (exit $rc): ${summary:-NO RESULT}
" ;;
esac
SWEEP_ROWS="${SWEEP_ROWS}| 2008 emit-guard cert @ 14330 | ${summary:-NO RESULT} | every test passed |
"

# The record is what check-sweep-record.sh takes as proof, and it reads only the commit, so a failed sweep leaves none.
if [ -n "$FAILED" ]; then
  echo
  echo "FAIL: the sweep did not pass, and nothing was recorded. Full output: /tmp/ss-sweep-*.log"
  printf "%s" "$FAILED"
  exit 1
fi

# Appended, never rewritten: the history of what was swept is the point.
mkdir -p "$(dirname "$RECORD")"
if [ ! -f "$RECORD" ]; then
  {
    echo "# Genuine-binary sweep results"
    echo ""
    echo "Appended by \`scripts/run-genuine-sweep.sh\`. CI cannot run this sweep -- no pre-2017 SQL"
    echo "Server Linux image exists -- so this file is the standing evidence that it ran, and against what."
  } > "$RECORD"
fi
{
  echo ""
  echo "## $SWEEP_STARTED - commit $SWEEP_SHA"
  echo ""
  echo "| Target | Result | Expected |"
  echo "|---|---|---|"
  printf "%s" "$SWEEP_ROWS"
} >> "$RECORD"
echo
echo "Recorded in $RECORD for commit $SWEEP_SHA -- commit it alongside the work it certifies."
