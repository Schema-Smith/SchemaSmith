#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
#
# The multi-engine integration suite as several test processes per engine, against the same engines run-gate.sh uses.
#
# Within one process, tests that run Program.Main share one in-process lock, so NUnit workers barely overlap them;
# separate processes do. Each process runs from its own copy of the build output, with its own TEMP, because
# SchemaQuench writes its logs and deployment summary beside the binary and its default checkpoints under TEMP.
# scripts/suite_processes.py deals each engine's fixtures to its processes by the time the newest earlier NUnit result
# that ran them recorded, and afterwards checks that each process ran exactly the tests it was given: a filter that selects nothing
# passes, so a short count fails the run whatever the exit codes say.
#
# Settings, all optional:
#   GATE_ENGINES=SqlServer,MySQL      the engines to run, as in run-gate.sh (default: all four)
#   SUITE_PROCESSES=SqlServer=4,...   processes per engine (default 4 each)
#   SUITE_ENGINES_AT_ONCE=all|one     run the engines' processes together, or one engine after another (default: one)
#   SUITE_DRY_RUN=1                   build, plan and print the processes and expected counts; run no test
#   SUITE_RECORD_LEDGER=1             record a green run in the gate ledger as run-gate.sh does (default: off; all four
#                                     engines only, since a subset leaves out the tests in no engine's category)
# A MySQL or MariaDb fixture in the ServerGlobal category sets a global that breaks other tests, so with several
# processes it runs in one more, started when that engine's others have ended. The globals the tests set are read before
# and after each engine's processes, and a difference fails the run: a killed setter cannot put its value back.
# The unit projects run first, as run-gate.sh runs them. The run refuses to start while an engine holds a database
# named like a test database, and names every database it leaves.
cd "$(dirname "$0")/.." || exit 1
set -u
. scripts/gate-ledger.sh
gate_require_pretest || exit 1
py=$(find_python) || exit 1
if ! "$py" -B scripts/suite_processes_test.py > /dev/null 2>&1; then
  echo "scripts/suite_processes_test.py failed; the planner is not trusted:"; "$py" -B scripts/suite_processes_test.py; exit 1
fi

all_engines=SqlServer,PostgreSQL,MySQL,MariaDb
engines=${GATE_ENGINES:-$all_engines}
processes=${SUITE_PROCESSES:-SqlServer=4,PostgreSQL=4,MySQL=4,MariaDb=4}
at_once=${SUITE_ENGINES_AT_ONCE:-one}
case "$at_once" in all|one) ;; *) echo "SUITE_ENGINES_AT_ONCE is 'all' or 'one', not '$at_once'"; exit 1 ;; esac
dry=${SUITE_DRY_RUN:-0}
if [ "${SUITE_RECORD_LEDGER:-0}" = 1 ] && [ "$engines" != "$all_engines" ]; then
  echo "SUITE_RECORD_LEDGER=1 needs all four engines: $engines leaves out the tests in no engine's category, which the unit and SQL Server gates hold."
  exit 1
fi
results="TestResults/suite-processes/$(date +%Y%m%d-%H%M%S)"
mkdir -p "$results/nunit"
results="$(cd "$results" && pwd)"
native() { if command -v cygpath > /dev/null; then cygpath -w "$1"; else printf '%s' "$1"; fi; }
integration=(Schema/Schema.IntegrationTests DataTongs/DataTongs.IntegrationTests SchemaTongs/SchemaTongs.IntegrationTests
             SchemaQuench/SchemaQuench.IntegrationTests)
units=(Schema/Schema.UnitTests SchemaQuench/SchemaQuench.UnitTests SchemaTongs/SchemaTongs.UnitTests DataTongs/DataTongs.UnitTests
       SchemaShears/SchemaShears.UnitTests)

# Every process this script starts is ended by its own id on a stop or a failure; a test host it left behind is found
# by its command line, which names this run's folder and nothing else.
pids=()
end_own_processes() {
  local p
  for p in "${pids[@]}"; do kill "$p" 2> /dev/null; done
  if command -v powershell > /dev/null; then
    powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.CommandLine -like '*$(native "$results")*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force -ErrorAction SilentlyContinue }"
  elif command -v pkill > /dev/null; then
    pkill -f "$results/" 2> /dev/null
  fi
}
trap 'echo "Stopped: ending this run'"'"'s processes."; end_own_processes; exit 130' INT TERM
# The copies go however the run ends: a refusal, a failure or a stop leaves only results and logs.
trap 'rm -rf "$results/bin" "$results/tmp"' EXIT

# One query's rows from an engine, asked inside the container that publishes the engine's port, with the test settings' login.
# The password goes into the client's own variable and is never printed.
ask_engine() {
  local engine=$1 sql=$2 settings=SchemaQuench/SchemaQuench.IntegrationTests/test.settings.json section port user pass container
  case "$engine" in MariaDb) section=MariaDB ;; *) section=$engine ;; esac
  read -r port user < <("$py" -c "import json,sys; s=json.load(open(sys.argv[1], encoding='utf-8-sig'))[sys.argv[2]]; print(s['Port'], s['User'])" "$settings" "$section" | tr -d '\r')
  pass=$("$py" -c "import json,sys; print(json.load(open(sys.argv[1], encoding='utf-8-sig'))[sys.argv[2]]['Password'])" "$settings" "$section" | tr -d '\r')
  container=$(docker ps --filter "publish=$port" --format '{{.Names}}' | head -n1)
  [ -n "$container" ] || { echo "ASK-FAILED: no container publishes port $port for $engine" >&2; return 1; }
  local out
  out=$(case "$engine" in
    SqlServer) MSYS_NO_PATHCONV=1 SQLCMDPASSWORD="$pass" docker exec -e SQLCMDPASSWORD "$container" /opt/mssql-tools18/bin/sqlcmd -C \
                 -S localhost -U "$user" -h -1 -W -Q "SET NOCOUNT ON; $sql" ;;
    PostgreSQL) MSYS_NO_PATHCONV=1 PGPASSWORD="$pass" docker exec -e PGPASSWORD "$container" psql -h 127.0.0.1 -U "$user" -d postgres \
                 -Atc "$sql" ;;
    MySQL) MSYS_NO_PATHCONV=1 MYSQL_PWD="$pass" docker exec -e MYSQL_PWD "$container" mysql -h 127.0.0.1 -u"$user" -N \
                 -e "$sql" ;;
    MariaDb) MSYS_NO_PATHCONV=1 MYSQL_PWD="$pass" docker exec -e MYSQL_PWD "$container" mariadb -h 127.0.0.1 -u"$user" -N \
                 -e "$sql" ;;
  esac) || { echo "ASK-FAILED: the $engine client could not answer: $sql" >&2; return 1; }
  printf '%s\n' "$out" | tr -d '\r' | sed '/^$/d' | sort
}
list_databases() {
  case "$1" in
    SqlServer) ask_engine "$1" "SELECT name FROM sys.databases" ;;
    PostgreSQL) ask_engine "$1" "SELECT datname FROM pg_database" ;;
    *) ask_engine "$1" "SELECT schema_name FROM information_schema.schemata" ;;
  esac
}
globals_sql=$("$py" -B scripts/suite_processes.py globals-sql | tr -d '\r')
# read_globals <when> <engine>...: only the MySQL family's tests set a global they must put back.
read_globals() {
  local when=$1 e; shift
  for e in "$@"; do
    case "$e" in MySQL|MariaDb) ask_engine "$e" "$globals_sql" > "$results/globals-$when-$e.txt" || status=1 ;; esac
  done
}
compare_globals() {
  local n=$1 e changed; shift
  for e in "$@"; do
    case "$e" in MySQL|MariaDb) ;; *) continue ;; esac
    changed=$("$py" -B scripts/suite_processes.py globals-changed --before "$results/globals-before-$e.txt" --after "$results/globals-after-$e.txt") && continue
    status=1
    echo "SERVER GLOBAL CHANGED: $n left $e with a different value; the tests after this ran under it. Put it back by hand:"
    printf '%s\n' "${changed:-the reading failed}" | sed 's/^/    /'
  done
}

echo "-- build: started $(date +%H:%M:%S)"
dotnet build SchemaSmith.sln -v q --nologo > "$results/build.log" 2>&1 || { tail -n 30 "$results/build.log"; exit 1; }

status=0
if [ "$dry" != 1 ]; then bash scripts/check-gate-listings.sh "$results/listings" || status=1; fi

# One copy of each integration project's build output: discovery runs from it, and each process gets a copy of it.
copy_of() { local src=$1/bin/Debug/net10.0 dest=$2; rm -rf "$dest"; mkdir -p "$dest"; cp -r "$src/." "$dest/"; }
for p in "${integration[@]}"; do
  n=$(basename "$p")
  copy_of "$p" "$results/bin/$n/base"
  ( cd "$results/bin/$n/base" && dotnet test "$n.dll" --list-tests -- NUnit.DumpXmlTestDiscovery=true > ../discovery.log 2>&1 ) \
    || { echo "$n: discovery failed (see $results/bin/$n/discovery.log)"; exit 1; }
  "$py" -B scripts/suite_processes.py plan --dump "$results/bin/$n/base/Dump/D_$n.dll.dump" --project "$n" \
    --processes "$processes" --engines "$engines" --out "$results/$n.plan.json" || exit 1
done
if [ "$dry" = 1 ]; then
  echo "Dry run: no test was run. Plans: $results/*.plan.json"
  rm -rf "$results/bin"; exit 0
fi

IFS=, read -r -a engine_list <<< "$engines"
for e in "${engine_list[@]}"; do
  list_databases "$e" > "$results/databases-before-$e.txt" || exit 1
  found=$("$py" -B scripts/suite_processes.py leftover-names < "$results/databases-before-$e.txt")
  if [ -n "$found" ]; then
    echo "$e already holds databases named like test databases; drop them or let their run finish first:"; echo "$found"
    exit 1
  fi
  echo "$e: $(wc -l < "$results/databases-before-$e.txt") databases, none named like a test database"
done

for p in "${units[@]}"; do
  n=$(basename "$p")
  echo "-- $n: started $(date +%H:%M:%S)"
  dotnet test "$p/$n.csproj" --no-build --settings coverage.runsettings --collect "XPlat Code Coverage" \
    --results-directory "$results" --logger "trx;LogFileName=$n.trx" \
    -- NUnit.TestOutputXml=nunit NUnit.OutputXmlFolderMode=RelativeToResultDirectory > "$results/$n.console.log" 2>&1 || status=1
  grep -E "^(Passed!|Failed!)|^  Failed " "$results/$n.console.log"
  echo "-- $n: ended $(date +%H:%M:%S)"
done

# A copied .dll is not a project, so dotnet test cannot find the coverage collector in the NuGet cache by itself.
packages="$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //' | tr -d '\r')"
coverlet_version="$(grep -o 'coverlet.collector" Version="[^"]*"' Directory.Packages.props | grep -o '[0-9][0-9.]*')"
collector_dir="${packages%/}/coverlet.collector/$coverlet_version/build/netstandard2.0"
command -v cygpath > /dev/null && collector_dir="$(cygpath -u "$collector_dir")"
[ -d "$collector_dir" ] || { echo "The coverage collector is not at $collector_dir; restore the solution first."; exit 1; }

# One process: its copy, its TEMP, its filter; the NUnit XML goes to nunit/<project>.<bin>.xml for the count check.
run_bin() {
  local n=$1 bin=$2 filter=$3 dir="$results/bin/$n/$2" tmp="$results/tmp/$n/$2"
  rm -rf "$dir"; mkdir -p "$dir"; cp -r "$results/bin/$n/base/." "$dir/"; rm -rf "$dir/Dump"; mkdir -p "$tmp"
  TMP="$(native "$tmp")" TEMP="$(native "$tmp")" TMPDIR="$tmp" \
    dotnet test "$(native "$dir/$n.dll")" --test-adapter-path "$(native "$collector_dir")" --filter "$filter" \
      --settings coverage.runsettings --collect "XPlat Code Coverage" --results-directory "$(native "$results")" \
      --logger "trx;LogFileName=$n.$bin.trx" \
      -- NUnit.TestOutputXml="nunit/$n.$bin" NUnit.OutputXmlFolderMode=RelativeToResultDirectory > "$results/$n.$bin.console.log" 2>&1
}

# Waits for the processes started for one group, in order, keeping each one's exit status.
run_group() {
  local n=$1; shift
  local names=() started=$SECONDS b filter i rc
  pids=()
  for b in "$@"; do
    filter=$("$py" -B scripts/suite_processes.py filter --plan "$results/$n.plan.json" --bin "$b" | tr -d '\r')
    run_bin "$n" "$b" "$filter" & pids+=($!); names+=("$b")
  done
  for i in "${!pids[@]}"; do
    wait "${pids[$i]}"; rc=$?
    [ $rc -eq 0 ] || status=1
    echo "  $n.${names[$i]}: exit $rc -- $(grep -E '^(Passed|Failed)!' "$results/$n.${names[$i]}.console.log" | sed 's/ - .*//')"
    grep -E '^\s+Failed [A-Za-z]|^(One|)TearDown (failed|:)' "$results/$n.${names[$i]}.console.log" | sed "s/^/    /"
  done
  pids=()
  echo "  group wall $((SECONDS - started)) s; results folder $(du -sh "$results" | cut -f1) on disk with this group's copies"
}

for p in "${integration[@]}"; do
  n=$(basename "$p")
  echo "-- $n: started $(date +%H:%M:%S)"
  if [ "$at_once" = all ]; then sets=("${engine_list[*]} Other"); else sets=("${engine_list[@]}" Other); fi
  for set in "${sets[@]}"; do
    read -r -a members <<< "$set"
    read_globals before "${members[@]}"
    for when in beside after; do
      group=()
      while read -r e b; do
        case " $set " in *" $e "*) group+=("$b") ;; esac
      done < <("$py" -B scripts/suite_processes.py bins --when "$when" --plan "$results/$n.plan.json" | tr -d '\r')
      [ ${#group[@]} -gt 0 ] && run_group "$n" "${group[@]}"
    done
    read_globals after "${members[@]}"
    compare_globals "$n" "${members[@]}"
  done
  for d in "$results/nunit/$n".*/; do
    [ -d "$d" ] || continue
    b=$(basename "$d"); [ -f "$d/$n.xml" ] && mv "$d/$n.xml" "$results/nunit/$b.xml"; rmdir "$d" 2> /dev/null
  done
  "$py" -B scripts/suite_processes.py check --plan "$results/$n.plan.json" --results "$results/nunit" || status=1
  echo "-- $n: ended $(date +%H:%M:%S)"
  rm -rf "$results/bin/$n" "$results/tmp/$n"
done

case ",$engines," in *,PostgreSQL,*) bash scripts/run-pgvector-leg.sh || status=1 ;; esac
"$py" -B scripts/suite_processes.py start-times --results "$results/nunit" --out "$results/per-test-start-times.tsv"
"$py" -B scripts/suite-overhead.py "$results/nunit"
command -v reportgenerator > /dev/null 2>&1 \
  && reportgenerator "-reports:$(native "$results")/**/coverage.cobertura.xml" "-targetdir:$(native "$results/coverage-merged")" "-reporttypes:Cobertura" \
    > "$results/reportgenerator.log" 2>&1 \
  || echo "Coverage: reportgenerator is missing or could not merge the coverage files (see $results/reportgenerator.log)."
partial=(); [ "$engines" = "$all_engines" ] || partial=(--partial-engines "$engines")
"$py" -B scripts/check-coverage-thresholds.py "$results/coverage-merged/Cobertura.xml" "${partial[@]}" || status=1

for e in "${engine_list[@]}"; do
  list_databases "$e" > "$results/databases-after-$e.txt" || { status=1; continue; }
  left=$(comm -13 "$results/databases-before-$e.txt" "$results/databases-after-$e.txt")
  if [ -n "$left" ]; then echo "$e: this run left these databases:"; echo "$left"; status=1; fi
done
rm -rf "$results/bin" "$results/tmp"
echo "Results: $results ($(du -sh "$results" | cut -f1) on disk after the copies were deleted)"

if [ $status -eq 0 ] && [ "${SUITE_RECORD_LEDGER:-0}" = 1 ]; then
  gate_record unit suite-sqlserver suite-postgresql suite-mysql
fi
exit $status
