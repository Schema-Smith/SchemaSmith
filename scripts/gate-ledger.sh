# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
# Sourced by the local gate scripts: a run needs the pre-test checks to have passed on the tree it tests, and a pass is
# recorded for the pre-push hook (scripts/gate_ledger.py, scripts/git-hooks/pre-push). A CI run keeps no ledger.
gate_py() { "$(command -v python3 || command -v python)" scripts/gate_ledger.py "$@"; }
gate_require_pretest() { [ -n "${CI:-}" ] && return 0; gate_py require-pretest "$@"; }
gate_record() { [ -n "${CI:-}" ] && return 0; gate_py record "$@"; }
