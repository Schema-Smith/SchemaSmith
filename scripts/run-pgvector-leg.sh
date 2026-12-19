#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# The PostgreSQL tests that need the pgvector extension, which neither CI's postgres images nor the demo server carry, so
# without this leg nothing runs them. One memory-capped container of the official pgvector image for the newest
# PostgreSQL major CI runs, set up by CI's own script, removed afterwards. run-gate.sh runs it with the PostgreSQL suite.
# Usage: scripts/run-pgvector-leg.sh   (needs Docker and a Debug build)
cd "$(dirname "$0")/.." || exit 1
set -u
. scripts/ci-steps-local.sh
export TEST_USER='TestUser' TEST_PASSWORD='aCa2d805-41E5@40c4!98e7#92F93zzxo176'
image='pgvector/pgvector:1.0.0-pg19'
port=15519
cleanup() { docker rm -fv schemasmith-pgvector-leg >/dev/null 2>&1; }
trap cleanup EXIT
cleanup
docker pull -q "$image" >/dev/null || { echo "pgvector leg: could not pull $image"; exit 1; }
docker run -d --name schemasmith-pgvector-leg --memory 2g --memory-swap 2g \
  -e POSTGRES_USER="$TEST_USER" -e POSTGRES_PASSWORD="$TEST_PASSWORD" -e POSTGRES_DB=TestMain \
  -p "$port:5432" "$image" >/dev/null || { echo "pgvector leg: could not start $image"; exit 1; }
if ! setup=$(ci_postgres_setup schemasmith-pgvector-leg "$port" 2>&1); then
  echo "pgvector leg: CI's PostgreSQL setup failed:"; echo "$setup" | tail -3; exit 1
fi
status=0
run() {
  local out
  out=$(SmithySettings_PostgreSQL__Port=$port dotnet test "$1" -c Debug --no-build --filter "TestCategory=PostgreSQL&($2)" \
        --logger "console;verbosity=normal" 2>&1)
  local rc=$?
  # A filter that selects nothing, or a run where pgvector was not found, passes vacuously: count what ran.
  local passed; passed=$(echo "$out" | grep -cE '^\s+Passed ')
  echo "pgvector leg: $(basename "$1" .csproj): $(echo "$out" | grep -aE '^Test Run (Successful|Failed|Aborted)' | tail -1), $passed passed"
  if [ "$rc" -ne 0 ] || [ "$passed" -lt "$3" ]; then
    echo "$out" | grep -aE '^\s+(Failed|Skipped) ' | head -8 | sed 's/^/    /'; status=1
  fi
}
run DataTongs/DataTongs.IntegrationTests/DataTongs.IntegrationTests.csproj "Name~ExtensionType_PgVector" 2
run SchemaQuench/SchemaQuench.IntegrationTests/SchemaQuench.IntegrationTests.csproj "FullyQualifiedName~ExtensionTypeRoundTripTests" 1
exit $status
