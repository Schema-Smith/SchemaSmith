#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# The gate map is checked against the test sources (GateFolderAgreementTests); this checks that reading of the sources
# against NUnit. It lists the tests each gate's filter selects from the built integration binaries, then runs
# GateListingAgreementTests on the listings. run-gate.sh runs it after its build. No database is used.
# Usage: scripts/check-gate-listings.sh <output folder>   (needs a Debug build)
cd "$(dirname "$0")/.." || exit 1
set -u
out="${1:?usage: scripts/check-gate-listings.sh <output folder>}"
mkdir -p "$out" && out="$(cd "$out" && { pwd -W 2>/dev/null || pwd; })" || exit 1
filters=(all TestCategory={SqlServer,PostgreSQL,MySQL,MariaDb,Validate,DataDirectory,Encryption}
         TestCategory=DisposableServer{,Objects,SqlServer,PostgreSQL,MySQL,MariaDb}
         FullyQualifiedName~{GenuineOldBinary,GenuineSql2008EmitGuardCert,FileStream.FileStreamDeployTests,FileStream.DeployPathFileStreamTests})
list_project() {
  local tool="$1" n="$1.IntegrationTests" f args settings bin rc=0
  bin="$tool/$n/bin/Debug/net10.0"; shift
  for f in "$@"; do
    args=(--filter "$f"); settings=(NUnit.DisplayName=FullName)
    [ "$f" = all ] && args=() && settings+=(NUnit.DumpXmlTestDiscovery=true)
    dotnet test "$bin/$n.dll" --list-tests ${args[@]+"${args[@]}"} -- "${settings[@]}" \
      > "$out/$f/$n.txt" 2>&1 || { echo "Listing failed: $n, $f ($out/$f/$n.txt)"; rc=1; }
    [ "$f" = all ] && { mv "$bin/Dump/D_$n.dll.dump" "$out/all/$n.xml" && rmdir "$bin/Dump" || rc=1; }
  done
  return $rc
}
for f in "${filters[@]}"; do mkdir -p "$out/$f"; done
pids=(); status=0
# Two listings at a time per project.
half=$(( ${#filters[@]} / 2 ))
for tool in Schema SchemaQuench SchemaTongs DataTongs; do
  list_project "$tool" "${filters[@]:0:half}" & pids+=($!)
  list_project "$tool" "${filters[@]:half}" & pids+=($!)
done
for pid in "${pids[@]}"; do wait "$pid" || status=1; done
[ $status -eq 0 ] || exit 1
GATE_LISTINGS="$out" dotnet test Schema/Schema.UnitTests/Schema.UnitTests.csproj -c Debug --no-build \
  --filter "FullyQualifiedName~GateListingAgreementTests" > "$out/agreement.log" 2>&1
rc=$?
# A filter that selects nothing exits 0, so the count is part of the pass.
if [ $rc -eq 0 ] && grep -qE "^Passed! .*Passed: +2," "$out/agreement.log"; then
  echo "Gate listings: the sources and NUnit agree on ${#filters[@]} filters."
else
  echo "Gate listings: the source reading and NUnit disagree, or the comparison did not run (exit $rc)."
  cat "$out/agreement.log"
  exit 1
fi
