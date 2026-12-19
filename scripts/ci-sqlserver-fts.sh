#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Installs full-text search into a SQL Server container at the engine's own build. The images keep no dpkg record of
# mssql-server, so installing mssql-server-fts alone pulls the newest engine of the line and the leg tests that build
# instead of the image's pin. Both packages are installed at the build the engine reports, or the step fails.
# Usage: scripts/ci-sqlserver-fts.sh <container>
set -euo pipefail
c=$1
attempt() { local n; for n in 1 2 3; do "$@" && return 0; sleep $((n * 10)); done; return 1; }

build=""
for _ in $(seq 1 90); do
  build=$(docker logs "$c" 2>&1 | grep -m1 -oE 'Microsoft SQL Server [0-9]+ \([^)]*\) \(KB[0-9]+\) - [0-9.]+' | grep -oE '[0-9.]+$' || true)
  [ -n "$build" ] && break
  sleep 2
done
[ -n "$build" ] || { echo "could not read the engine's build from $c's start-up log" >&2; exit 1; }

attempt docker exec -u 0 "$c" apt-get update -qq
attempt docker exec -u 0 "$c" sh -c 'command -v curl >/dev/null || DEBIAN_FRONTEND=noninteractive apt-get install -y -qq curl'
attempt docker exec -u 0 "$c" sh -c '
  set -e
  . /etc/os-release
  case "$VERSION_ID" in
    18.04) PROD=2017 ;;
    20.04) PROD=2019 ;;
    22.04) PROD=2022 ;;
    24.04) PROD=2025 ;;
    *) echo "unsupported Ubuntu base $VERSION_ID for mssql-server-fts" >&2; exit 1 ;;
  esac
  curl -fsSL "https://packages.microsoft.com/config/ubuntu/${VERSION_ID}/mssql-server-${PROD}.list" -o /etc/apt/sources.list.d/mssql-server.list'
attempt docker exec -u 0 "$c" apt-get update -qq
attempt docker exec -u 0 -e BUILD="$build" "$c" sh -c '
  set -e
  server=$(apt-cache madison mssql-server | awk "{print \$3}" | grep "^$BUILD-" | head -1)
  fts=$(apt-cache madison mssql-server-fts | awk "{print \$3}" | grep "^$BUILD-" | head -1)
  [ -n "$server" ] && [ -n "$fts" ] || { echo "mssql-server and mssql-server-fts $BUILD are not both in the repository" >&2; exit 1; }
  DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --allow-downgrades "mssql-server=$server" "mssql-server-fts=$fts"'
echo "Full-text installed at the engine's own build, $build."
