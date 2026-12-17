#!/usr/bin/env python3
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""Write a release tag's PostgreSQL helper signatures as the baseline PostgreSqlSignatureCompatibilityTests holds the
current ones against. Run it after each release, from the repository root:

    python3 scripts/pg-signature-baseline.py v2026.12.0
"""
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = str(Path(__file__).resolve().parent.parent)
tag = sys.argv[1]
out = Path(REPO, "Schema", "Schema.UnitTests", "Scripts", "PostgreSQL", "previous-release-signatures.json")


def git(*args):
    return subprocess.run(["git", "-C", REPO, *args], capture_output=True, text=True, encoding="utf-8", errors="replace").stdout


sigs = {}
for path in git("ls-tree", "-r", "--name-only", tag, "Schema/Scripts/PostgreSQL/").split():
    text = git("show", f"{tag}:{path}")
    for m in re.finditer(r'CREATE\s+OR\s+REPLACE\s+(?:PROCEDURE|FUNCTION)\s+"SchemaSmith"\."(\w+)"(?:\s|--[^\n]*\n)*\((.*?)\)\s*(?:RETURNS|LANGUAGE|AS|SET|\n)', text, re.S | re.I):
        params = re.sub(r"--[^\n]*", "", m.group(2))
        parsed = []
        for p in (x.strip() for x in re.split(r",(?![^(]*\))", params)):
            if not p:
                continue
            words = p.split()
            name = words[1] if words[0].lower() in ("in", "out", "inout") else words[0]
            parsed.append({"name": name.lower(), "default": bool(re.search(r"(=|\bDEFAULT\b)", p, re.I))})
        sigs.setdefault(m.group(1), []).append(parsed)

doc = {"release": tag, "signatures": dict(sorted(sigs.items()))}
with open(out, "w", encoding="utf-8", newline="\n") as f:
    json.dump(doc, f, indent=1)
    f.write("\n")
print(len(sigs), "helpers")
