#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Runs the integration fixtures a change touches on the oldest and the newest band of each engine they belong to. A new
# test is most often red on one of those two, and a full sweep reaches that band hours in: run this first.
#
# Usage: bash scripts/run-changed-tests.sh [base]
#   base   what to compare the working tree with, uncommitted and new files included. Default: git merge-base origin/main HEAD
#
# A quick look, not a gate: it records no pass. The sweeps start, cap and remove the containers
# (scripts/run-floor-sweep.sh, scripts/run-modern-band-sweep.sh); scripts/changed_tests.py picks the fixtures.
cd "$(dirname "$0")/.." || exit 1
set -u
. scripts/gate-ledger.sh
. scripts/require-images.sh
py=$(find_python) || exit 1
base=${1:-$(git merge-base origin/main HEAD)}
if ! base=$(git rev-parse --verify --quiet "${base:-none}^{commit}"); then
  echo "No commit to compare with. Usage: bash scripts/run-changed-tests.sh [base]" >&2; exit 2
fi

results="TestResults/changed-tests/$(date +%Y%m%d-%H%M%S)"
mkdir -p "$results"
"$py" scripts/changed_tests.py plan "$base" "$results" || exit 1
echo "This is a quick look: it records no gate pass."

engines=() images=()
for engine in postgres mysql mariadb sqlserver; do
  [ -f "$results/$engine.fixtures" ] || continue
  legs=$("$py" scripts/ci_matrix.py "$engine") && bands=$(echo "$legs" | "$py" scripts/changed_tests.py bands "$engine") || exit 1
  echo "$bands" > "$results/$engine.bands"
  engines+=("$engine"); images+=($bands)
done
if [ ${#engines[@]} -eq 0 ]; then
  echo "Nothing to run on a band."
  rm -r "$results"
  exit 0
fi
ss_require_images "${images[@]}" || { echo "FAIL: nothing was run."; exit 1; }
gate_require_pretest || exit 1
echo "Building..."
if ! dotnet build SchemaSmith.sln -c Debug -v q --nologo > "$results/build.log" 2>&1; then
  grep -E 'error ' "$results/build.log" | sort -u | head -5
  echo "FAIL: the build failed ($results/build.log)."; exit 1
fi

native() { if command -v cygpath >/dev/null; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

# <lane> <engine>... : the bands of these engines, one after another. The tools write logs beside the binary and
# checkpoints under TEMP, so tests running side by side get a copy of the build and a TEMP of their own.
run_lane() {
  local bin="$results/.bin$1" engine band project dir sweep rc; shift
  for engine in "$@"; do
    for project in $(cut -f1 "$results/$engine.fixtures" | sort -u); do
      [ -d "$bin/$project" ] && continue
      mkdir -p "$bin/$project"
      cp -r "${project%%.*}/$project/bin/Debug/net10.0/." "$bin/$project/"
    done
    sweep=scripts/run-floor-sweep.sh
    [ "$engine" = sqlserver ] && sweep=scripts/run-modern-band-sweep.sh
    while read -r band <&3; do
      dir="$results/$engine-${band##*:}"
      mkdir -p "$dir/.tmp"
      echo "$engine ${band##*:}: started $(date +%H:%M:%S), log $dir/run.log"
      "$py" scripts/changed_tests.py filter "$results/$engine.fixtures" "$bin" > "$dir/tests"
      TMP="$(native "$PWD/$dir/.tmp")" TEMP="$(native "$PWD/$dir/.tmp")" TMPDIR="$PWD/$dir/.tmp" KEEP_CONTAINERS=0 \
        SWEEP_TESTS="$dir/tests" FLOOR_FILTER="$band" BAND_FILTER="$band" bash "$sweep" > "$dir/run.log" 2>&1
      rc=$?
      "$py" scripts/changed_tests.py result "$results/$engine.fixtures" "$rc" "$engine ${band##*:}" \
        $(find "$dir" -maxdepth 1 -name '*.trx') > "$dir/result" 2>&1 || touch "$results/.failed"
      echo "$engine ${band##*:}: ended $(date +%H:%M:%S)"
      rm -rf "$dir/.tmp"
    done 3< "$results/$engine.bands"
  done
}

# Two lanes, so two database containers at most.
lanes=("" "")
for i in "${!engines[@]}"; do lanes[i % 2]+=" ${engines[i]}"; done
# Job control gives each lane a process group, so an interrupt ends its sweep and tests too, and the sweep's exit trap
# removes its container.
pids=()
interrupted() {
  local p s
  echo "Interrupted: stopping the bands and removing their containers."
  for p in "${pids[@]}"; do kill -TERM -- "-$p" 2>/dev/null; done
  wait
  # The lane ends before its sweep, whose exit trap may still be removing the container.
  for p in "${pids[@]}"; do
    for s in $(seq 1 60); do kill -0 -- "-$p" 2>/dev/null || break; sleep 1; done
  done
  rm -rf "$results"/.bin* "$results"/*/.tmp
  exit 130
}
trap interrupted INT TERM
set -m
for i in 0 1; do
  [ -n "${lanes[i]}" ] || continue
  run_lane "$i" ${lanes[i]} &
  pids+=($!)
done
set +m
wait
rm -rf "$results"/.bin*

echo ""
status=0
for engine in "${engines[@]}"; do
  while read -r band; do
    # A band whose lane died before it leaves no result.
    cat "$results/$engine-${band##*:}/result" 2>/dev/null || { echo "$engine ${band##*:}: NOT RUN -- FAIL"; status=1; }
  done < "$results/$engine.bands"
  "$py" scripts/changed_tests.py unrun "$results/$engine.fixtures" $(find "$results/$engine-"* -maxdepth 1 -name '*.trx') || status=1
done
[ -e "$results/.failed" ] && status=1
echo ""
echo "Logs: $results/<engine>-<band>/run.log. No gate pass was recorded."
if [ $status -eq 0 ]; then
  echo "PASS: the changed fixtures are green on each engine's oldest and newest band."
else
  echo "FAIL: see the lines above."
fi
exit $status
