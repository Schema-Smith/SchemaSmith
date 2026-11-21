#!/usr/bin/env bash
# Run a tool from the SchemaSmith 2.8.0 install that sits beside your current one.
#   ../schemasmith-2.8.0.sh <schemaquench|schematongs> [arguments...]
# It looks in $SCHEMASMITH_280, or ~/schemasmith-2.8.0 when that isn't set (where install.sh puts it with
# INSTALL_DIR="$HOME/schemasmith-2.8.0").
set -u
tool="${1:?usage: $0 <schemaquench|schematongs> [arguments...]}"; shift
dir="${SCHEMASMITH_280:-$HOME/schemasmith-2.8.0}"
case "$tool" in
  schemaquench) camel=SchemaQuench ;;
  schematongs) camel=SchemaTongs ;;
  *) echo "usage: $0 <schemaquench|schematongs> [arguments...]" >&2; exit 2 ;;
esac
for exe in "$dir/$tool" "$dir/$camel" "$dir/$camel.exe"; do
  [ -f "$exe" ] && exec "$exe" "$@"
done
echo "$0: no $camel in $dir. Install 2.8.0 there, or set SCHEMASMITH_280 to the folder that holds it." >&2
exit 1
