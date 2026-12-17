#!/usr/bin/env bash
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
#
# runtime-floor.sh <releases.json> <bundle-dir>...
#
# Fails (exit 1) unless every tool in every bundle carries the .NET runtime Microsoft lists as the latest for its
# channel. <releases.json> is Microsoft's release metadata for the channel
# (https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json); its "latest-runtime" is the
# floor, so the floor moves with each .NET patch release and nobody has to remember to raise it. A self-contained
# single-file tool names the runtime it carries in its embedded deps ("runtimepack.Microsoft.NETCore.App.Runtime.<rid>/
# <version>"). A tool that names none, a bundle with no tools, and a metadata file with no "latest-runtime" all fail:
# the check fails closed.
set -uo pipefail

if [ "$#" -lt 2 ]; then
  echo "usage: runtime-floor.sh <releases.json> <bundle-dir>..." >&2
  exit 2
fi

METADATA="$1"
shift

floor="$(sed -n 's/.*"latest-runtime"[[:space:]]*:[[:space:]]*"\([0-9][0-9.]*\)".*/\1/p' "$METADATA" 2>/dev/null | head -n 1)"
if [ -z "$floor" ]; then
  echo "::error::No \"latest-runtime\" in $METADATA, so the runtime floor is unknown; the release stops here." >&2
  exit 1
fi
echo "Runtime floor (Microsoft's latest-runtime): $floor"

# True when $1 is an older version than $2.
older() { [ "$1" != "$2" ] && [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | head -n 1)" = "$1" ]; }

fails=0
for dir in "$@"; do
  found=0
  while IFS= read -r -d '' tool; do
    found=1
    carried="$(grep -aoE 'runtimepack\.Microsoft\.NETCore\.App\.Runtime\.[A-Za-z0-9-]+/[0-9][0-9.]*[0-9]' "$tool" | sed 's#.*/##' | sort -uV | head -n 1)"
    if [ -z "$carried" ]; then
      echo "::error::$tool names no .NET runtime pack, so its runtime cannot be checked." >&2
      fails=$((fails + 1))
    elif older "$carried" "$floor"; then
      echo "::error::$tool carries .NET runtime $carried, older than Microsoft's latest $floor." >&2
      fails=$((fails + 1))
    else
      echo "ok   $tool: $carried"
    fi
  done < <(find "$dir" -type f \( -name SchemaQuench -o -name SchemaTongs -o -name DataTongs -o -name SchemaShears \
                               -o -name SchemaQuench.exe -o -name SchemaTongs.exe -o -name DataTongs.exe \
                               -o -name SchemaShears.exe \) -print0)
  if [ "$found" -eq 0 ]; then
    echo "::error::$dir holds none of the four tools." >&2
    fails=$((fails + 1))
  fi
done

[ "$fails" -eq 0 ] || exit 1
