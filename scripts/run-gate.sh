#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Full multi-engine green gate: unit + integration across all engines.
# GATE_ENGINES=SqlServer,PostgreSQL limits the integration tests to those engines (MySQL and MariaDb are the other two);
# GATE_ENGINES=none runs the unit gate alone. The unit gate (the unit projects and the integration tests that use no
# database) always runs. A pass is recorded for the pre-push hook, per engine.
set -u
. scripts/gate-ledger.sh
gate_require_pretest || exit 1
py=$(find_python) || { echo "FAIL: Python 3 is needed to read the results."; exit 1; }
filter=()
if [ -n "${GATE_ENGINES:-}" ]; then
  selected='TestCategory=Validate|TestCategory=NoDatabase'
  for engine in ${GATE_ENGINES//,/ }; do
    case "$engine" in
      none) ;;
      SqlServer) selected="$selected|TestCategory=SqlServer|TestCategory=CrossEngine" ;;
      PostgreSQL|MySQL|MariaDb) selected="$selected|TestCategory=$engine" ;;
      *) echo "GATE_ENGINES: '$engine' is not SqlServer, PostgreSQL, MySQL, MariaDb or none."; exit 1 ;;
    esac
  done
  filter=(--filter "$selected")
fi
# Every run keeps a TRX per project, so a failure that does not reproduce alone still has its message and output.
results="TestResults/gate/$(date +%Y%m%d-%H%M%S)"
dotnet build SchemaSmith.sln -v q --nologo || exit 1
mkdir -p "$results"
status=0
# The gate map trusts a reading of the test sources; here, with the binaries built, NUnit checks that reading.
bash scripts/check-gate-listings.sh "$results/listings" || status=1
# Coverage as CI collects it, so the thresholds CI's coverage gate enforces can be read here before a push. The unit gate
# alone could meet none of them, so it collects none, and with no server to share its projects run side by side.
coverage=(--collect "XPlat Code Coverage"); [ "${GATE_ENGINES:-}" = none ] && coverage=()
run_project() {
  local p="$1" n scope=() status=0 console_skips xml_skips
  n="$(basename "$p")"
  # NUnit's result XML as well (in $results/nunit): it times each fixture including its one-time setup and teardown.
  case "$n" in *IntegrationTests) scope=("${filter[@]}") ;; esac
  # A run that matches no test is red. Without a database some integration projects have no test, and the listings say so.
  local listed=("$results/listings/TestCategory=Validate/$n.txt" "$results/listings/TestCategory=NoDatabase/$n.txt")
  if [ "${GATE_ENGINES:-}" = none ] && [ -f "${listed[0]}" ] && [ -f "${listed[1]}" ] && ! grep -q '^    ' "${listed[@]}"; then
    echo "-- $n: no test runs without a database"
    return 0
  fi
  echo "-- $n: started $(date +%H:%M:%S)"
  # The whole console output is kept beside the TRX; only the summary lines are shown.
  dotnet test "$p/$n.csproj" --no-build "${scope[@]}" --settings coverage.runsettings "${coverage[@]}" \
    --results-directory "$results" --logger "trx;LogFileName=$n.trx" \
    -- RunConfiguration.TreatNoTestsAsError=true NUnit.TestOutputXml=nunit NUnit.OutputXmlFolderMode=RelativeToResultDirectory 2>&1 \
    | tee "$results/$n.console.log" | "$py" -B scripts/suite_processes.py summary
  # The filter would otherwise decide the script's exit status, and a red run would read as green. A failed one-time
  # teardown (a test database left behind) exits non-zero under a "Passed!" summary, so its lines are shown too.
  [ "${PIPESTATUS[0]}" -eq 0 ] || status=1
  # A test skipped in a fixture's one-time setup is in NUnit's XML count and missing from the console's.
  console_skips=$(grep -oE "Skipped: +[0-9]+" "$results/$n.console.log" | tail -n1 | grep -oE "[0-9]+")
  xml_skips=$(grep -oE '<test-run [^>]*' "$results/nunit/$n.xml" 2>/dev/null | grep -oE ' skipped="[0-9]+"' | grep -oE "[0-9]+")
  echo "-- $n: ended $(date +%H:%M:%S); skipped ${console_skips:-?} by the console, ${xml_skips:-?} by NUnit's XML"
  return $status
}
pids=()
for p in Schema/Schema.UnitTests SchemaQuench/SchemaQuench.UnitTests SchemaTongs/SchemaTongs.UnitTests \
         DataTongs/DataTongs.UnitTests SchemaShears/SchemaShears.UnitTests \
         Schema/Schema.IntegrationTests DataTongs/DataTongs.IntegrationTests \
         SchemaTongs/SchemaTongs.IntegrationTests SchemaQuench/SchemaQuench.IntegrationTests; do
  if [ "${GATE_ENGINES:-}" = none ]; then run_project "$p" & pids+=($!); else run_project "$p" || status=1; fi
done
for pid in "${pids[@]}"; do wait "$pid" || status=1; done
echo "TRX results: $results"
# The PostgreSQL tests that need pgvector, which the demo server lacks: a leg of their own, with the PostgreSQL suite.
case ",${GATE_ENGINES:-PostgreSQL}," in *,PostgreSQL,*) bash scripts/run-pgvector-leg.sh || status=1 ;; esac
"$py" scripts/suite-overhead.py "$results/nunit"
# CI merges coverage from every leg, old engines included; the demo engines alone land a few tenths under it, well above
# every threshold, so a full run enforces CI's thresholds. An engine-subset run lacks the other engines' paths: it reports.
if [ ${#coverage[@]} -gt 0 ]; then
  command -v reportgenerator >/dev/null 2>&1 \
    && reportgenerator "-reports:$results/**/coverage.cobertura.xml" "-targetdir:$results/coverage-merged" "-reporttypes:Cobertura" \
      > "$results/reportgenerator.log" 2>&1 \
    || echo "Coverage: reportgenerator is missing or could not merge the coverage files (see $results/reportgenerator.log)."
  "$py" scripts/check-coverage-thresholds.py "$results/coverage-merged/Cobertura.xml" \
    ${GATE_ENGINES:+--partial-engines "$GATE_ENGINES"} || status=1
fi
if [ $status -eq 0 ]; then
  engines=",${GATE_ENGINES:-SqlServer,PostgreSQL,MySQL,MariaDb},"
  gates=(unit)
  case "$engines" in *,SqlServer,*) gates+=(suite-sqlserver) ;; esac
  case "$engines" in *,PostgreSQL,*) gates+=(suite-postgresql) ;; esac
  case "$engines" in *,MySQL,*) case "$engines" in *,MariaDb,*) gates+=(suite-mysql) ;; esac ;; esac
  gate_record "${gates[@]}"
fi
exit $status
