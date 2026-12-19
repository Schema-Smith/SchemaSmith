#!/usr/bin/env bash
# Paths below are repo-relative; this anchors the script so it runs from anywhere.
cd "$(dirname "$0")/.." || exit 1
# Full multi-engine green gate: unit + integration across all engines.
# GATE_ENGINES=SqlServer,PostgreSQL limits the integration tests to those engines (MySQL and MariaDb are the other two);
# the unit tests always run. A pass is recorded for the pre-push hook, per engine.
set -u
. scripts/gate-ledger.sh
gate_require_pretest || exit 1
filter=()
[ -n "${GATE_ENGINES:-}" ] && filter=(--filter "$(echo "$GATE_ENGINES" | sed 's/[^,]\{1,\}/TestCategory=&/g; s/,/|/g')")
# Every run keeps a TRX per project, so a failure that does not reproduce alone still has its message and output.
results="TestResults/gate/$(date +%Y%m%d-%H%M%S)"
dotnet build SchemaSmith.sln -v q --nologo || exit 1
status=0
for p in Schema/Schema.UnitTests SchemaQuench/SchemaQuench.UnitTests SchemaTongs/SchemaTongs.UnitTests \
         DataTongs/DataTongs.UnitTests SchemaShears/SchemaShears.UnitTests \
         Schema/Schema.IntegrationTests DataTongs/DataTongs.IntegrationTests \
         SchemaTongs/SchemaTongs.IntegrationTests SchemaQuench/SchemaQuench.IntegrationTests; do
  n="$(basename "$p")"
  # NUnit's result XML as well (in $results/nunit): it times each fixture including its one-time setup and teardown.
  scope=(); case "$n" in *IntegrationTests) scope=("${filter[@]}") ;; esac
  # Coverage as CI collects it, so the thresholds CI's coverage gate enforces can be read here before a push.
  dotnet test "$p/$n.csproj" --no-build "${scope[@]}" --settings coverage.runsettings --collect "XPlat Code Coverage" \
    --results-directory "$results" --logger "trx;LogFileName=$n.trx" \
    -- NUnit.TestOutputXml=nunit NUnit.OutputXmlFolderMode=RelativeToResultDirectory 2>&1 \
    | grep -E "^(Passed!|Failed!)|^  Failed |^(One|)TearDown (failed|:)"
  # The grep would otherwise decide the script's exit status, and a red run would read as green. A failed one-time
  # teardown (a test database left behind) exits non-zero under a "Passed!" summary, so its lines are shown too.
  [ "${PIPESTATUS[0]}" -eq 0 ] || status=1
done
echo "TRX results: $results"
# The PostgreSQL tests that need pgvector, which the demo server lacks: a leg of their own, with the PostgreSQL suite.
case ",${GATE_ENGINES:-PostgreSQL}," in *,PostgreSQL,*) bash scripts/run-pgvector-leg.sh || status=1 ;; esac
py=$(find_python) && "$py" scripts/suite-overhead.py "$results/nunit"
# CI merges coverage from every leg, old engines included; this merges the demo engines' run. Report-only until the
# difference between the two is measured, so a gap that only the old engines' code paths close cannot read as a red.
if command -v reportgenerator >/dev/null 2>&1; then
  reportgenerator "-reports:$results/**/coverage.cobertura.xml" "-targetdir:$results/coverage-merged" "-reporttypes:Cobertura" \
    > "$results/reportgenerator.log" 2>&1 \
    && "$py" scripts/check-coverage-thresholds.py "$results/coverage-merged/Cobertura.xml" --report-only \
    || echo "Coverage: could not merge or read the coverage files (see $results/reportgenerator.log)."
else
  echo "Coverage: reportgenerator is not installed (dotnet tool install -g dotnet-reportgenerator-globaltool); CI's thresholds were not read."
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
