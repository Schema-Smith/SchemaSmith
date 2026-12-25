#!/usr/bin/env python3
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""The static checks that must pass before any local test sweep starts. They take about a minute.

    python3 scripts/pretest.py [--base origin/main]     the checks, then the marker
    python3 scripts/pretest.py --lint-only [--base REF]  the lint alone; writes no marker

1. Lint: the code-quality bot's most frequent patterns, in .cs lines added on the branch (working tree included).
2. Copyright headers, as .github/workflows/copyright-header-check.yml checks them, over tracked and new files.
3. Demo schemas: every shipped package file against its committed editor schema, as the validate-demo-schemas workflow
   checks them on a pull request (scripts/validate-demo-schemas.mjs; needs Node.js, and installs ajv as that workflow
   does when it is missing). The product validates with .NET, which accepts patterns that editors (ECMA-262) reject.
4. Script tests: the self-test of the GitHub Action, the Docker image, the release gate and install.sh, each when the
   branch changes a file in its folder, as the workflow of each does on a pull request. install.sh's stand-ins need
   Linux or macOS and a zsh; elsewhere the check says it was left to CI.
5. Additional local checks: when this clone's git config sets schemasmith.pretestExtraChecks, that command runs from
   the repository root, and it must pass too. Nothing in the repository sets it.

Every check runs even after one fails, so one run reports everything. On a pass the script writes
.git/schemasmith-pretest-ok, naming the working tree's content hash (scripts/gate_ledger.py computes the same one). The
gate scripts refuse to start, and the pre-push hook refuses a push, without a marker for the tree they test or push.
"""
import os
import re
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def git(*args):
    return subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, encoding="utf-8",
                          errors="replace").stdout


# (slug, name, pattern, hint). A finding is waived by a comment on the line above it: // prepush-allow: <slug> -- <reason>
RULES = [
    ("path-combine", "Path.Combine", re.compile(r"\bPath\.Combine\s*\("),
     "use Path.Join( - Path.Combine drops earlier args when a later one is rooted"),
    ("generic-catch", "Generic catch", re.compile(r"catch\s*\(\s*(System\.)?Exception[\s)]"),
     "catch a specific exception type instead of Exception"),
    # Allman braces put a bare catch alone on its line, so both forms are matched.
    ("bare-catch", "Bare catch", re.compile(r"catch\s*\{|^\s*catch\s*$"),
     "catch a specific exception type instead of a bare catch"),
]
NULL_CHECK = re.compile(r"(?<![\w.])([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\?\.")
MEMBER_START = re.compile(r"^\s*(\[|(public|private|protected|internal|static)\b.*\()")


def code_part(line):
    slash = line.find("//")
    return line if slash < 0 else line[:slash]


def assigns(code, expr):
    return re.search(r"(?<![\w.])" + re.escape(expr) + r"\s*=(?!=)", code) is not None


def lint(base):
    merge_base = git("merge-base", base, "HEAD").strip() or base
    diff = git("diff", "--unified=10", merge_base, "--", "*.cs").splitlines()
    # A new file nobody has added is in no diff, so each one is diffed against nothing.
    for untracked in git("ls-files", "--others", "--exclude-standard", "--", "*.cs").splitlines():
        diff += git("diff", "--no-index", "--unified=0", "--", "/dev/null", untracked).splitlines()
    if not diff:
        return [f"Pre-push lint: no .cs changes vs {base} - nothing to scan."], True

    cache = {}

    def waived(path, line_no, slug):
        if not path or line_no < 2:
            return False
        if path not in cache:
            full = os.path.join(ROOT, path)
            cache[path] = open(full, encoding="utf-8", errors="replace").read().splitlines() if os.path.exists(full) else []
        lines = cache[path]
        if line_no - 2 >= len(lines):
            return False
        return re.search(r"//\s*prepush-allow:\s*" + re.escape(slug) + r"\s*--\s*\S", lines[line_no - 2]) is not None

    findings = []
    path = None
    new_line = 0
    # Null-check-then-dereference: an expression read with ?. and then with a plain . within 20 lines of the same hunk.
    # The ?. may sit on an unchanged line; the plain read must be on an added one. A heuristic: it cannot see a guard
    # that returns early, so a real one is waived with prepush-allow: null-deref.
    null_checked = {}

    def update_null_checked(code, line_no):
        nonlocal null_checked
        if MEMBER_START.search(code):
            null_checked = {}
        for expr in list(null_checked):
            if assigns(code, expr):
                del null_checked[expr]
        for m in NULL_CHECK.finditer(code):
            expr = m.group(1)
            if not assigns(code, expr):
                null_checked[expr] = line_no

    for raw in diff:
        if raw.startswith("+++ b/"):
            path = raw[6:]
            continue
        if raw.startswith("@@"):
            m = re.search(r"\+(\d+)", raw)
            if m:
                new_line = int(m.group(1))
            null_checked = {}
            continue
        if raw.startswith("+") and not raw.startswith("+++"):
            content = raw[1:]
            code = code_part(content)
            if MEMBER_START.search(code):
                null_checked = {}
            for expr in list(null_checked):
                if new_line - null_checked[expr] > 20:
                    del null_checked[expr]
                    continue
                if re.search(r"(?<![\w.?])" + re.escape(expr) + r"\.(?!\?)", code) and not waived(path, new_line, "null-deref"):
                    findings.append((path, new_line, "Null-checked, then dereferenced",
                                     f"'{expr}' is read with ?. on line {null_checked[expr]}; bind it once "
                                     f"(if ({expr} is not {{ }} x) return;) and use x", content.strip()))
            update_null_checked(code, new_line)
            for slug, name, pattern, hint in RULES:
                if pattern.search(code) and not waived(path, new_line, slug):
                    findings.append((path, new_line, name, hint, content.strip()))
            new_line += 1
            continue
        if not raw.startswith("-"):
            # A context line advances the new-file counter, and a ?. on it still makes a later plain read suspect.
            update_null_checked(code_part(raw[1:]), new_line)
            new_line += 1

    if not findings:
        return [f"Pre-push lint clean - no known bot patterns in added .cs lines vs {base}."], True
    out = [f"{len(findings)} likely bot finding(s) in added lines:", ""]
    for f, line_no, rule, hint, text in findings:
        out += [f"  {f}:{line_no}  [{rule}]", f"      {text}", f"      -> {hint}"]
    out += ["", "Fix the line reported above: a file often holds several matches, and fixing the first one leaves the",
            "flagged one in place. (LINQ Where/Select and IDisposable are bot patterns too, but not grep-safe.)"]
    return out, False


CS_HEADER = "// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0."
SQL_HEADER = "-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0."
EXCLUDED = re.compile(r"(^|/)(bin|obj|Demos|TestProducts|MigrationScripts)/|^demo/")


def first_line(path):
    with open(os.path.join(ROOT, path), encoding="utf-8", errors="replace") as f:
        return f.readline().rstrip("\r\n").lstrip("﻿")


def copyright_headers():
    listed = lambda spec: git("ls-files", "--cached", "--others", "--exclude-standard", "--", spec).splitlines()
    missing, checked = [], 0
    for path in listed("*.cs"):
        if EXCLUDED.search(path) or not os.path.exists(os.path.join(ROOT, path)):
            continue
        checked += 1
        if first_line(path) != CS_HEADER:
            missing.append(path)
    for path in listed("Schema/Scripts/*.sql"):
        if not os.path.exists(os.path.join(ROOT, path)):
            continue
        checked += 1
        if first_line(path) != SQL_HEADER:
            missing.append(path)
    if missing:
        return [f"MISSING header: {p}" for p in missing], False
    return [f"{checked} files, all carry the header."], True


def demo_schemas():
    node = shutil.which("node")
    if not node:
        return ["node is not on PATH: install Node.js 22 or later; the validate-demo-schemas workflow runs this check "
                "on every pull request."], False
    if not os.path.exists(os.path.join(ROOT, "node_modules", "ajv", "package.json")):
        npm = shutil.which("npm")
        installed = npm and subprocess.run([npm, "install", "ajv@8", "--no-save", "--no-audit", "--no-fund"], cwd=ROOT,
                                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        if not installed or installed.returncode != 0:
            return ["could not install ajv@8 with npm (run: npm install ajv@8 --no-save --no-audit --no-fund)."], False
    done = subprocess.run([node, os.path.join("scripts", "validate-demo-schemas.mjs")], cwd=ROOT, capture_output=True,
                          text=True, encoding="utf-8", errors="replace")
    lines = (done.stdout + done.stderr).strip().splitlines() or ["no output."]
    return (lines[-2:], True) if done.returncode == 0 else (lines, False)


# Each script test, the shells it takes, and the paths its workflow watches.
SCRIPT_TESTS = [
    ("action/tests/run-tests.sh", [], ("action.yml", "action/")),
    ("packaging/docker/tests/run-tests.sh", [], ("packaging/docker/",)),
    ("scripts/release-gate/tests/run-tests.sh", [], ("scripts/release-gate/", "scripts/ci_path_filter.py", ".github/ci-tested-paths.txt")),
    ("packaging/install/tests/run-tests.sh", ["sh", "bash", "dash", "zsh"], ("packaging/install/",)),
]


def find_bash():
    if os.name != "nt":
        return shutil.which("bash")
    # Git's own: a bare "bash" on Windows can resolve to the WSL launcher, which fails without a Linux distribution.
    own = os.path.join(git("--exec-path").strip(), "..", "..", "..", "bin", "bash.exe")
    return os.path.normpath(own) if os.path.exists(own) else shutil.which("bash")


def script_tests(base):
    since = git("merge-base", base, "HEAD").strip() or base
    changed = git("diff", "--name-only", since).splitlines() + git("ls-files", "--others", "--exclude-standard").splitlines()
    report, ok = [], True
    for test, shells, watched in SCRIPT_TESTS:
        if not any(path.startswith(watched) for path in changed):
            continue
        absent = [s for s in shells if os.name == "nt" or not shutil.which(s)]
        if absent:
            report.append(f"{test}: LEFT TO CI, it needs Linux or macOS with {', '.join(shells)}.")
            continue
        done = subprocess.run([find_bash(), test, *shells], cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if done.returncode == 0:
            report.append(f"{test}: passed.")
        else:
            ok = False
            report += [f"{test}: FAILED (exit {done.returncode})", *(f"  {line}" for line in (done.stdout + done.stderr).splitlines()[-40:])]
    return report or ["no script with its own test changed."], ok


def extra_checks():
    command = git("config", "--get", "schemasmith.pretestExtraChecks").strip()
    if not command:
        return ["none configured."], True
    sys.stdout.flush()
    done = subprocess.run(command, cwd=ROOT, shell=True)
    return ([f"passed ({command})."], True) if done.returncode == 0 else ([f"FAILED ({command})."], False)


def main(argv):
    base = argv[argv.index("--base") + 1] if "--base" in argv else "origin/main"
    if "--lint-only" in argv:
        lines, ok = lint(base)
        print("\n".join(lines))
        return 0 if ok else 1

    failed = []
    for label, check in (("lint", lambda: lint(base)), ("copyright", copyright_headers),
                         ("demo-schemas", demo_schemas), ("script-tests", lambda: script_tests(base)), ("extra", extra_checks)):
        lines, ok = check()
        for line in lines:
            print(f"  [{label}] {line}")
        if not ok:
            failed.append(label)

    git_dir = git("rev-parse", "--absolute-git-dir").strip()
    marker = os.path.join(git_dir, "schemasmith-pretest-ok")
    if failed:
        if os.path.exists(marker):
            os.remove(marker)
        print(f"PRE-TEST CHECKS FAILED: {', '.join(failed)}. Fix these before starting any test sweep.")
        return 1
    tree = subprocess.run([sys.executable, os.path.join(ROOT, "scripts", "gate_ledger.py"), "tree"], cwd=ROOT,
                          capture_output=True, text=True).stdout.strip()
    if not re.fullmatch(r"[0-9a-f]{40}", tree):
        print(f"PRE-TEST CHECKS: could not compute the tree hash ('{tree}').")
        return 1
    head = git("rev-parse", "HEAD").strip()
    with open(marker, "w", encoding="ascii", newline="\n") as f:
        f.write(f"{tree} {head}\n")
    print(f"PRE-TEST CHECKS PASSED for tree {tree[:12]} (HEAD {head[:9]}). Test sweeps may start.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
