# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Sourced by the local scripts: prints the first of the names given (python3, then python, when none are) that runs as
# Python 3. Asked its version rather than looked up: Windows puts a placeholder named python3 on PATH that does not run.
find_python() {
  local name
  [ $# -gt 0 ] || set -- python3 python
  for name in "$@"; do
    case "$("$name" --version 2>/dev/null)" in "Python 3"*) echo "$name"; return 0 ;; esac
  done
  echo "No Python 3 runs here, and this script needs one. Tried: $*." >&2
  return 1
}
