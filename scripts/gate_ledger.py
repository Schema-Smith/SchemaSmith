#!/usr/bin/env python3
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""The local gate ledger behind the pre-push hook.

  tree                 the working tree's content hash (tracked and new files, ignored ones left out)
  require-pretest [--commit C]   exit 1 unless the pre-test marker names the working tree (or commit C's tree). A sweep's own
                       record under docs/development may have changed since; a push still needs the marker of its tree
  record [--commit C] GATE...    record that GATE passed on its inputs in the working tree (or in commit C)
  check-push BASE [C] [--target REF]   exit 1 unless every gate the changes from BASE to C (HEAD) reach passed on C's
                       inputs; for a REF other than main with no open pull request (a backup push), the pre-test checks only
  why GATE [--commit C]          the files that make GATE stale: what changed among its inputs since the tree it last passed on
  inputs GATE          the hash of GATE's inputs in the working tree
  band-pass GATE BAND HASH   record that one BAND of GATE passed on inputs HASH; exit 1, recording nothing, when the
                       working tree's inputs are no longer those
  bands-open GATE BAND...    the BANDs with no recorded pass on the working tree's inputs, one per line
  reaching GATE        of the paths on standard input, those that feed GATE ('genuine' is the old-server sweep)
  map                  every tracked or new file and the gates it feeds, tab-separated
  selects              every filter the gates select tests with, one per line
  check-map            exit 1 when a tracked file is in no group besides 'any' and not in 'none'
  status [--commit C]  read-only: each gate as match or stale for the working tree (or commit C's tree), when and on
                       which commit it last passed ('+' when the tree held uncommitted changes), and the pre-test marker; a pass measured elsewhere on C is recorded with record --commit C GATE

A gate's inputs are the groups and scripts scripts/gate-inputs.json names for it. The ledger and the marker live in the git
directory, so they never travel with the branch.
"""
import datetime
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = subprocess.run(["git", "rev-parse", "--show-toplevel"], capture_output=True, text=True, check=True).stdout.strip()
GIT_DIR = subprocess.run(["git", "rev-parse", "--absolute-git-dir"], capture_output=True, text=True, check=True, cwd=ROOT).stdout.strip()
MAP = json.load(open(os.path.join(ROOT, "scripts", "gate-inputs.json"), encoding="utf-8"))
LEDGER = os.path.join(GIT_DIR, "schemasmith-gates")
RECORD = re.compile(r"docs/development/[a-z-]+-results\.md\Z")
BANDS = os.path.join(GIT_DIR, "schemasmith-gate-bands")
MARKER = os.path.join(GIT_DIR, "schemasmith-pretest-ok")


def git(*args, env=None):
    return subprocess.run(["git", *args], capture_output=True, text=True, check=True, cwd=ROOT, env=env).stdout


def glob_regex(pattern):
    out, i = "", 0
    while i < len(pattern):
        if pattern.startswith("**/", i):
            out += "(?:.*/)?"
            i += 3
        elif pattern.startswith("**", i):
            out += ".*"
            i += 2
        elif pattern[i] == "*":
            out += "[^/]*"
            i += 1
        elif pattern[i] == "?":
            out += "[^/]"
            i += 1
        else:
            out += re.escape(pattern[i])
            i += 1
    return re.compile(out + r"\Z")


def matcher(patterns):
    regexes = [glob_regex(p) for p in patterns]
    return lambda path: any(r.match(path) for r in regexes)


GROUPS = {name: (matcher(g["include"]), matcher(g.get("exclude", []))) for name, g in MAP["groups"].items()}
NONE = matcher(MAP["none"])


def in_group(name, path):
    include, exclude = GROUPS[name]
    return include(path) and not exclude(path)


def gate_spec(gate):
    return MAP["genuineSweep"] if gate == "genuine" else MAP["gates"][gate]


def reaches(gate, path):
    spec = gate_spec(gate)
    return path in spec.get("scripts", []) or any(in_group(g, path) for g in spec["groups"])


def working_tree():
    # A copy of the index, so the user's own is untouched and git's stat cache spares rehashing unchanged files.
    with tempfile.TemporaryDirectory() as tmp:
        index = os.path.join(tmp, "index")
        real = os.path.join(GIT_DIR, "index")
        env = dict(os.environ, GIT_INDEX_FILE=index)
        if os.path.exists(real):
            shutil.copyfile(real, index)
        else:
            git("read-tree", "HEAD", env=env)
        git("add", "-A", env=env)
        return git("write-tree", env=env).strip()


def tree_of(args):
    # A gate that tests a commit (the Linux legs test HEAD as committed) is judged by that commit's tree.
    if "--commit" in args:
        return git("rev-parse", f"{args[args.index('--commit') + 1]}^{{tree}}").strip()
    return working_tree()


def entries(tree):
    for line in git("ls-tree", "-r", "-z", "--full-tree", tree).split("\0"):
        if line:
            meta, path = line.split("\t", 1)
            yield path, meta


def input_hash(gate, tree):
    lines = sorted(f"{meta}\t{path}" for path, meta in entries(tree) if reaches(gate, path))
    return hashlib.sha256("\n".join(lines).encode("utf-8")).hexdigest()


def read_ledger():
    if not os.path.exists(LEDGER):
        return {}
    return {gate: rest for gate, *rest in (line.split() for line in open(LEDGER, encoding="ascii") if line.strip())}


def passed_on(ledger, gate):
    """The input hash GATE last passed on; None when it never has."""
    return ledger[gate][0] if gate in ledger else None


def why(gate, tree, ledger):
    """(sentence, changed input paths) saying why GATE is or is not stale on tree."""
    if gate not in ledger:
        return f"{gate} has no recorded pass.", []
    if passed_on(ledger, gate) == input_hash(gate, tree):
        return f"{gate} has passed on these inputs.", []
    last = ledger[gate][1] if len(ledger[gate]) > 1 else None
    # The tree of an uncommitted run is reachable from no commit, so git may have collected it since.
    if not last or subprocess.run(["git", "cat-file", "-e", last], cwd=ROOT, capture_output=True).returncode != 0:
        return f"{gate} is stale; the tree it last passed on is not recorded or no longer in this repository, so what changed cannot be listed.", []
    changed = git("diff-tree", "-r", "-z", "--no-renames", "--name-only", last, tree).split("\0")
    paths = [p for p in changed if p and reaches(gate, p)]
    if not paths:
        return f"{gate} is stale because scripts/gate-inputs.json gives it other inputs than when it last passed.", []
    return f"{gate} is stale. Changed since it last passed:", paths


def only_records_changed(before, after):
    """Whether two trees differ in nothing but what the sweeps append to their own records."""
    if not before or subprocess.run(["git", "cat-file", "-e", before], cwd=ROOT, capture_output=True).returncode != 0:
        return False
    changed = [p for p in git("diff-tree", "-r", "-z", "--no-renames", "--name-only", before, after).split("\0") if p]
    return all(RECORD.match(p) for p in changed)


def require_pretest(tree, records_may_differ=False):
    marker = read_marker()
    if marker == tree or (records_may_differ and only_records_changed(marker, tree)):
        return True
    print("The pre-test checks have not passed on this tree. Run python3 scripts/pretest.py, fix what it reports, and start"
          " again: a test run on a tree they have not passed does not count toward a push.", file=sys.stderr)
    return False


def open_pull_request(branch):
    """True or False when GitHub answers; None when it cannot be asked (no gh, no network, not signed in)."""
    gh = shutil.which("gh")
    if not gh:
        return None
    try:
        result = subprocess.run([gh, "pr", "list", "--head", branch, "--state", "open", "--json", "number", "--jq", "length"],
                                capture_output=True, text=True, cwd=ROOT, timeout=60)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode != 0 or not result.stdout.strip().isdigit():
        return None
    return int(result.stdout.strip()) > 0


def needs_full_record(target, has_open_pr):
    """A push CI reviews (main, or a branch a pull request is open on) needs every gate; a backup push does not."""
    if not target or not target.startswith("refs/heads/"):
        return True
    branch = target[len("refs/heads/"):]
    if branch == "main":
        return True
    return has_open_pr(branch) is not False


def gate_status(tree, ledger, marker):
    """(name, 'match' or 'stale', what to run) for the pre-test marker and each gate, judged on tree."""
    rows = [("pre-test", "match" if marker == tree else "stale", "python3 scripts/pretest.py")]
    for gate, spec in MAP["gates"].items():
        rows.append((gate, "match" if passed_on(ledger, gate) == input_hash(gate, tree) else "stale", spec["run"]))
    return rows


def bands_open(lines, gate, bands, inputs):
    """Which of a gate's bands have no pass on these inputs. A run adds a line per band, so two runs can record at once."""
    passed = {fields[1] for fields in map(str.split, lines) if len(fields) > 2 and fields[0] == gate and fields[2] == inputs}
    return [band for band in bands if band not in passed]


def recorded(tree, commit, now):
    """What a ledger line says after the input hash: the tree, the commit ('+' when the tree is not that commit's), the time."""
    head = git("rev-parse", commit).strip()
    return [tree, head[:12] + ("" if git("rev-parse", f"{head}^{{tree}}").strip() == tree else "+"), now.strftime("%Y-%m-%dT%H:%M")]


def last_pass(ledger, gate):
    """When and where GATE last passed; '' for a line written before that was recorded."""
    return f"last passed {ledger[gate][3].replace('T', ' ')} on {ledger[gate][2]}" if len(ledger.get(gate, [])) > 3 else ""


def read_marker():
    return open(MARKER, encoding="ascii").read().split()[0] if os.path.exists(MARKER) else None


def main(argv):
    command = argv[1] if len(argv) > 1 else ""
    if command == "tree":
        print(working_tree())
        return 0
    if command == "require-pretest":
        return 0 if require_pretest(tree_of(argv[2:]), records_may_differ=True) else 1
    if command == "record":
        tree = tree_of(argv[2:])
        args = argv[2:]
        gates = args[:args.index("--commit")] + args[args.index("--commit") + 2:] if "--commit" in args else args
        ledger = read_ledger()
        where = recorded(tree, args[args.index("--commit") + 1] if "--commit" in args else "HEAD", datetime.datetime.now())
        for gate in gates:
            ledger[gate] = [input_hash(gate, tree), *where]
        with open(LEDGER, "w", encoding="ascii") as f:
            for gate, values in sorted(ledger.items()):
                f.write(f"{gate} {' '.join(values)}\n")
        print(f"Recorded the pass of {', '.join(gates)}.")
        return 0
    if command == "check-push":
        args = argv[2:]
        target = args[args.index("--target") + 1] if "--target" in args else None
        if "--target" in args:
            del args[args.index("--target"):args.index("--target") + 2]
        base = args[0]
        commit = args[1] if len(args) > 1 else "HEAD"
        if not needs_full_record(target, open_pull_request):
            if not require_pretest(git("rev-parse", f"{commit}^{{tree}}").strip()):
                return 1
            print(f"Backup push to {target}: no pull request is open on it, so the pre-test checks are enough.")
            return 0
        changed = [p for p in git("diff", "--name-only", f"{base}...{commit}").splitlines() if p]
        head_tree = git("rev-parse", f"{commit}^{{tree}}").strip()
        if not require_pretest(head_tree):
            return 1
        ledger = read_ledger()
        stale = []
        for gate, spec in MAP["gates"].items():
            if any(reaches(gate, p) for p in changed) and passed_on(ledger, gate) != input_hash(gate, head_tree):
                stale.append(f"  {gate}: {spec['run']}")
        if stale:
            print("These gates have not passed on what this push carries. Run each, then push again:", file=sys.stderr)
            print("\n".join(stale), file=sys.stderr)
            return 1
        if any(reaches("genuine", p) for p in changed):
            # A bare "bash" on Windows resolves System32's WSL launcher before PATH, which fails without a Linux distro.
            check = subprocess.run([shutil.which("bash") or "bash", "scripts/check-sweep-record.sh"], cwd=ROOT)
            if check.returncode != 0:
                print("The genuine-binary sweep record does not cover HEAD: run scripts/run-genuine-sweep.sh last, commit its record.", file=sys.stderr)
                return 1
        return 0
    if command == "selftest":
        def reached(path):
            return {g for g in [*MAP["gates"], "genuine"] if reaches(g, path)}
        engine_gates = {"suite-sqlserver", "suite-postgresql", "suite-mysql", "floor", "linux", "lctn1"}
        settings = {"settings", "settings-floor"}
        mysql = {"suite-mysql", "floor", "linux", "lctn1"}
        cases = {
            "Schema/Scripts/MariaDb/SchemaSmith_ColumnSrid.sql": {"unit"} | mysql | settings,
            "Schema/Scripts/SqlServer/SchemaSmith.ModifiedTableQuench.sql": {"unit", "suite-sqlserver", "genuine"} | settings,
            "SchemaQuench/ProductQuench.cs": {"unit", "genuine"} | engine_gates | settings,
            "SchemaQuench/SchemaQuench.UnitTests/ObjectNameSpellingTests.cs": {"unit"},
            "SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/DriftTests.cs": {"unit", "suite-sqlserver"},
            "SchemaQuench/SchemaQuench.IntegrationTests/PostgreSQL/DriftTests.cs": {"unit", "suite-postgresql", "floor"},
            "SchemaQuench/SchemaQuench.IntegrationTests/Shared/DriftSharedTests.cs": {"unit"} | engine_gates,
            "SchemaQuench/SchemaQuench.IntegrationTests/Shared/FixtureProduct.cs": {"unit", "genuine"} | engine_gates | settings,
            "Schema/Schema.IntegrationTests/TestHelper.cs": {"unit", "genuine"} | engine_gates | settings,
            "SchemaQuench/SchemaQuench.IntegrationTests/Validate/ValidateStaleSchemaTests.cs": {"unit"},
            "SchemaQuench/SchemaQuench.IntegrationTests/ServerSettings/ServerSettingsTests.cs": {"unit"} | settings,
            "Schema/Schema.IntegrationTests/GenuineOldBinary/OldBinaryStatementTests.cs": {"unit", "genuine"},
            "scripts/run-floor-sweep.sh": {"unit", "floor"},
            "docs/end-user/reference/schemaquench.md": {"unit"},
            # Only --Validate reads a package's committed schemas; a deploy does not.
            "TestProducts/PostgreSQL/ValidProduct/.json-schemas/tables.postgresql.schema": {"unit"},
            "TestProducts/PostgreSQL/ValidProduct/Product.json": {"unit", "suite-postgresql", "floor"},
            "Schema/README.md": {"unit"},
            "docs/development/genuine-sweep-results.md": set(),
        }
        wrong = [f"{path}: {sorted(reached(path))}, expected {sorted(want)}" for path, want in cases.items() if reached(path) != want]
        print("\n".join(wrong) or "selftest passed", file=sys.stderr if wrong else sys.stdout)
        return 1 if wrong else 0
    if command == "selftest-push-scope":
        cases = [
            ("refs/heads/main", lambda b: False, True),
            ("refs/heads/main", lambda b: None, True),
            ("refs/heads/release/anvil", lambda b: True, True),
            ("refs/heads/release/anvil", lambda b: False, False),
            ("refs/heads/release/anvil", lambda b: None, True),
            ("refs/tags/v1.0.0", lambda b: False, True),
            (None, lambda b: False, True),
        ]
        wrong = [f"{target} (pull request open: {lookup('x')}): full record {needs_full_record(target, lookup)}, expected {want}"
                 for target, lookup, want in cases if needs_full_record(target, lookup) != want]
        print("\n".join(wrong) or "selftest-push-scope passed", file=sys.stderr if wrong else sys.stdout)
        return 1 if wrong else 0
    if command == "status":
        tree = tree_of(argv[2:])
        print(f"Tree {tree[:12]}" + (f" (commit {argv[argv.index('--commit') + 1]})" if "--commit" in argv else " (working tree)"))
        ledger = read_ledger()
        for name, state, run in gate_status(tree, ledger, read_marker()):
            print("   ".join(part for part in (f"  {name:16} {state}", last_pass(ledger, name), run if state == "stale" else "") if part))
        return 0
    if command == "selftest-why":
        # From the empty tree to HEAD, so the answer does not depend on what this clone has recorded.
        head, empty = (git("rev-parse", f"{c}^{{tree}}").strip() for c in ("HEAD", "4b825dc642cb6eb9a060e54bf8d69288fbee4904"))
        ledger = {"unit": [input_hash("unit", head), head], "floor": [input_hash("floor", empty), empty], "linux": ["0" * 64], "lctn1": ["0" * 64, head]}
        got = {g: why(g, head, ledger) for g in ["unit", "floor", "linux", "lctn1", "settings"]}
        want = {"unit": "has passed", "floor": "Changed since", "linux": "cannot be listed", "lctn1": "other inputs", "settings": "no recorded pass"}
        wrong = [f"{g}: {got[g][0]!r}, expected '{text}'" for g, text in want.items() if text not in got[g][0]]
        if "scripts/run-floor-sweep.sh" not in got["floor"][1] or "SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/DriftTests.cs" in got["floor"][1]:
            wrong.append("floor: the changed inputs are not the ones that feed it")
        print("\n".join(wrong) or "selftest-why passed", file=sys.stderr if wrong else sys.stdout)
        return 1 if wrong else 0
    if command == "inputs":
        print(input_hash(argv[2], working_tree()))
        return 0
    if command == "band-pass":
        gate, band, inputs = argv[2:5]
        tree = working_tree()
        if input_hash(gate, tree) != inputs:
            print(f"{band} passed, but what feeds {gate} has changed since it started, so its pass is not recorded.", file=sys.stderr)
            return 1
        with open(BANDS, "a", encoding="ascii") as f:
            f.write(" ".join([gate, band, inputs, *recorded(tree, "HEAD", datetime.datetime.now())]) + "\n")
        return 0
    if command == "bands-open":
        lines = open(BANDS, encoding="ascii").read().splitlines() if os.path.exists(BANDS) else []
        print("\n".join(bands_open(lines, argv[2], argv[3:], input_hash(argv[2], working_tree()))))
        return 0
    if command == "selftest-records":
        def tree_with(path, text):
            with tempfile.TemporaryDirectory() as tmp:
                env = dict(os.environ, GIT_INDEX_FILE=os.path.join(tmp, "index"))
                git("read-tree", "HEAD", env=env)
                blob = subprocess.run(["git", "hash-object", "-w", "--stdin"], input=text, capture_output=True, text=True, check=True, cwd=ROOT).stdout.strip()
                git("update-index", "--add", "--cacheinfo", f"100644,{blob},{path}", env=env)
                return git("write-tree", env=env).strip()
        head = git("rev-parse", "HEAD^{tree}").strip()
        got = [only_records_changed(head, tree_with("docs/development/datadir-sweep-results.md", "a sweep's line\n")),
               only_records_changed(head, tree_with("docs/development/sql-script-conventions.md", "an edit\n")),
               only_records_changed("0" * 40, head), only_records_changed(None, head)]
        ok = got == [True, False, False, False]
        print("selftest-records passed" if ok else f"{got}, expected a record alone to pass", file=sys.stdout if ok else sys.stderr)
        return 0 if ok else 1
    if command == "selftest-bands":
        lines = ["floor a now tree", "floor b then tree", "linux c now tree", "floor d", "floor b now tree"]
        got = bands_open(lines, "floor", ["a", "b", "c", "d", "e"], "now")
        print("selftest-bands passed" if got == ["c", "d", "e"] else f"open: {got}, expected c, d and e", file=sys.stdout if got == ["c", "d", "e"] else sys.stderr)
        return 0 if got == ["c", "d", "e"] else 1
    if command == "selftest-status":
        tree = git("rev-parse", "HEAD^{tree}").strip()
        gates = list(MAP["gates"])
        ledger = {gates[0]: [input_hash(gates[0], tree), tree], gates[1]: ["0" * 64]}
        want = {"pre-test": "match", gates[0]: "match", gates[1]: "stale", **{g: "stale" for g in gates[2:]}}
        got = {name: state for name, state, _ in gate_status(tree, ledger, tree)}
        wrong = [f"{name}: {got.get(name)}, expected {state}" for name, state in want.items() if got.get(name) != state]
        if {name: state for name, state, _ in gate_status(tree, {}, "f" * 40)}["pre-test"] != "stale":
            wrong.append("pre-test: a marker for another tree reads as match")
        now = datetime.datetime(2026, 1, 2, 3, 4)
        head = git("rev-parse", "HEAD").strip()[:12]
        for passed_tree, said in ((tree, f"last passed 2026-01-02 03:04 on {head}"), ("0" * 40, f"last passed 2026-01-02 03:04 on {head}+")):
            line = last_pass({"unit": ["0" * 64, *recorded(passed_tree, "HEAD", now)]}, "unit")
            if line != said:
                wrong.append(f"last pass: {line!r}, expected {said!r}")
        if last_pass(ledger, gates[0]) or last_pass({}, gates[0]):
            wrong.append("a line without a time, or no line, names a last pass")
        if set(got) != set(want):
            wrong.append(f"rows {sorted(got)}, expected {sorted(want)}")
        print("\n".join(wrong) or "selftest-status passed", file=sys.stderr if wrong else sys.stdout)
        return 1 if wrong else 0
    if command == "why":
        sentence, paths = why(argv[2], tree_of(argv[3:]), read_ledger())
        print("\n".join([sentence, *(f"  {p}" for p in paths)]))
        return 0
    if command == "reaching":
        for path in sys.stdin.read().splitlines():
            if path and reaches(argv[2], path):
                print(path)
        return 0
    if command == "map":
        for path, _ in entries(working_tree()):
            print(path + "\t" + ",".join(g for g in [*MAP["gates"], "genuine"] if reaches(g, path)))
        return 0
    if command == "selects":
        print("\n".join(sorted({f for spec in [*MAP["gates"].values(), MAP["genuineSweep"]] for f in spec["selects"]})))
        return 0
    if command == "check-map":
        orphans = [p for p in git("ls-files").splitlines() if not NONE(p) and not any(in_group(g, p) for g in GROUPS if g != "any")]
        for p in orphans:
            print(f"  {p}", file=sys.stderr)
        if orphans:
            print("These tracked files feed no gate and are not listed under 'none' in scripts/gate-inputs.json.", file=sys.stderr)
        return 1 if orphans else 0
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.stdout.reconfigure(newline="\n")  # the bash scripts read it, and Windows' \r\n would leave a \r in each line
    sys.exit(main(sys.argv))
