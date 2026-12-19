#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# The FILESTREAM tests, which need a Windows SQL Server with FILESTREAM enabled: SQL Server on Linux refuses a FILESTREAM
# filegroup, so no CI leg, container or demo engine can run them. They are [Explicit] and carry no engine category.
# Each test Ignores when FILESTREAM is off, so this counts what passed: a run where FILESTREAM was not reachable fails.
# Usage: scripts/run-filestream-leg.sh [server]   (default localhost\SQL2016, Windows authentication; needs a Debug build)
# The instance needs FILESTREAM at Transact-SQL access or above (SQL Server Configuration Manager, or the
# FilestreamSettings WMI class, then sp_configure 'filestream access level', 1). Express is enough.
cd "$(dirname "$0")/.." || exit 1
set -u
server="${1:-localhost\\SQL2016}"
export SmithySettings_SqlServer__Server="$server" SmithySettings_SqlServer__User= SmithySettings_SqlServer__Password= \
  SmithySettings_SqlServer__Port=
results="TestResults/filestream/$(date +%Y%m%d-%H%M%S)"
mkdir -p "$results"
status=0
run() {
  local project="$1" class="$2" expected="$3" log="$results/$2.log"
  dotnet test "$project" -c Debug --no-build --filter "FullyQualifiedName~$class" --results-directory "$results" \
    --logger "trx;LogFileName=$class.trx" --logger "console;verbosity=normal" > "$log" 2>&1
  local rc=$? passed; passed=$(grep -cE '^\s+Passed ' "$log")
  echo "FILESTREAM leg: $class $passed/$expected passed on $server (exit $rc; $log)"
  [ "$rc" -eq 0 ] && [ "$passed" -eq "$expected" ] || status=1
}
run Schema/Schema.IntegrationTests/Schema.IntegrationTests.csproj FileStream.FileStreamDeployTests 11
run SchemaQuench/SchemaQuench.IntegrationTests/SchemaQuench.IntegrationTests.csproj FileStream.DeployPathFileStreamTests 2
[ $status -eq 0 ] || echo "FILESTREAM leg FAILED: a test failed, or fewer ran than expected (is FILESTREAM enabled on $server?)."
exit $status
