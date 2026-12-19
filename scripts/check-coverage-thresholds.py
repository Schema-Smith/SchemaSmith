# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""Fail the build if any product assembly or the solution total is below its line-coverage threshold.

Reads a merged Cobertura report (ReportGenerator output) and checks per-package line coverage.
Thresholds are a ratchet: raised over time, never lowered to make a red gate green
(see the CONTRIBUTING.md Code Coverage section).

Usage:
  check-coverage-thresholds.py <merged-cobertura.xml>                # enforce (exit 1 on breach)
  check-coverage-thresholds.py <merged-cobertura.xml> --report-only  # print only, always exit 0
  check-coverage-thresholds.py <merged-cobertura.xml> --partial-engines <list>
      # the local gate's engine-subset run: the other engines' code paths are not in the report, so print only
  check-coverage-thresholds.py selftest
"""
import os
import sys
import tempfile
import xml.etree.ElementTree as ET

# Per-project line-coverage thresholds (percent). Solution is computed from these packages only.
# Calibrated to ~1-2pt under the observed CI baseline.
THRESHOLDS = {
    "DataTongs": 92.0,
    "Schema": 93.0,
    "SchemaQuench": 91.0,
    "SchemaShears": 98.0,
    "SchemaTongs": 90.0,
}
SOLUTION_THRESHOLD = 91.0


def main(path, report_only, partial_engines=None):
    if partial_engines:
        print(f"Engine-subset run ({partial_engines}): the other engines' code paths are not covered, so the thresholds "
              "are reported, not enforced.")
        report_only = True
    if not os.path.isfile(path):
        print(f"COVERAGE GATE: no merged coverage report at {path}. Install ReportGenerator "
              "(dotnet tool install -g dotnet-reportgenerator-globaltool) and rerun.")
        if report_only:
            return
        sys.exit(1)
    root = ET.parse(path).getroot()
    results = {}
    sol_cov = sol_tot = 0
    seen = set()
    unknown = set()
    for pkg in root.findall(".//package"):
        name = pkg.get("name")
        lines = pkg.findall(".//line")
        tot = len(lines)
        cov = sum(1 for ln in lines if int(ln.get("hits")) > 0)
        if name in THRESHOLDS:
            seen.add(name)
            results[name] = (cov, tot)
            sol_cov += cov
            sol_tot += tot
        else:
            unknown.add(name)

    # Every product assembly has a threshold, so a package with none is a new assembly that would otherwise drop out of
    # the solution total unnoticed (or one coverage.runsettings should exclude).
    failures = [f"{name}: no threshold -- add one here (and in CONTRIBUTING.md), or exclude it in coverage.runsettings"
                for name in sorted(unknown)]
    for name in sorted(unknown):
        print(f"{name}: in the coverage report with no threshold")
    print("\nProject               line%    covered/total   threshold")
    print("-" * 60)
    for name, thr in THRESHOLDS.items():
        if name not in seen:
            failures.append(f"{name}: MISSING from coverage report")
            print(f"{name:20} MISSING")
            continue
        cov, tot = results[name]
        pct = (cov / tot * 100) if tot else 0.0
        status = "OK" if pct >= thr else "FAIL"
        print(f"{name:20}{pct:6.1f}%  {cov:>7}/{tot:<7}   >= {thr:.0f}%  {status}")
        if pct < thr:
            failures.append(f"{name}: {pct:.1f}% < {thr:.0f}%")

    sol_pct = (sol_cov / sol_tot * 100) if sol_tot else 0.0
    sol_status = "OK" if sol_pct >= SOLUTION_THRESHOLD else "FAIL"
    print("-" * 60)
    print(f"{'SOLUTION':20}{sol_pct:6.1f}%  {sol_cov:>7}/{sol_tot:<7}   >= {SOLUTION_THRESHOLD:.0f}%  {sol_status}")
    if sol_pct < SOLUTION_THRESHOLD:
        failures.append(f"SOLUTION: {sol_pct:.1f}% < {SOLUTION_THRESHOLD:.0f}%")

    if failures:
        print("\nCOVERAGE GATE: would FAIL on:")
        for f in failures:
            print(f"  - {f}")
        if report_only:
            print("\n(report-only mode — not failing the build)")
            return
        sys.exit(1)
    print("\nCoverage gate passed.")


def selftest():
    """A full run fails below a threshold or without a report; an engine-subset run and --report-only only print."""
    import subprocess

    def report(pct_schema):
        packages = []
        for name in THRESHOLDS:
            covered = pct_schema if name == "Schema" else 100
            lines = "".join(f'<line number="{i}" hits="{1 if i <= covered else 0}"/>' for i in range(1, 101))
            packages.append(f'<package name="{name}"><classes><class><lines>{lines}</lines></class></classes></package>')
        return f'<coverage><packages>{"".join(packages)}</packages></coverage>'

    cases = [
        ("a full run above every threshold passes", report(99), [], 0, "Coverage gate passed."),
        ("a full run below a threshold fails", report(90), [], 1, "Schema: 90.0% < 93%"),
        ("an engine-subset run below a threshold only reports", report(90), ["--partial-engines", "MySQL,MariaDb"], 0,
         "reported, not enforced"),
        ("--report-only below a threshold only reports", report(90), ["--report-only"], 0, "report-only mode"),
        ("a full run with no report fails", None, [], 1, "no merged coverage report"),
        ("an engine-subset run with no report only reports", None, ["--partial-engines", "PostgreSQL"], 0,
         "no merged coverage report"),
    ]
    failures = []
    with tempfile.TemporaryDirectory() as tmp:
        for label, xml, flags, want_exit, want_text in cases:
            path = os.path.join(tmp, "Cobertura.xml")
            if os.path.exists(path):
                os.remove(path)
            if xml is not None:
                with open(path, "w", encoding="utf-8") as f:
                    f.write(xml)
            run = subprocess.run([sys.executable, os.path.abspath(__file__), path, *flags], capture_output=True, text=True)
            out = run.stdout + run.stderr
            if run.returncode != want_exit or want_text not in out:
                failures.append(f"{label}: exit {run.returncode} (wanted {want_exit}), "
                                f"{'missing' if want_text not in out else 'has'} '{want_text}'\n{out}")
    for f in failures:
        print("FAIL - " + f)
    print(f"{len(cases) - len(failures)}/{len(cases)} coverage gate cases pass")
    sys.exit(1 if failures else 0)


if __name__ == "__main__":
    argv = sys.argv[1:]
    if argv == ["selftest"]:
        selftest()
    partial = None
    if "--partial-engines" in argv:
        i = argv.index("--partial-engines")
        if i + 1 >= len(argv):
            print("--partial-engines needs the engine list", file=sys.stderr)
            sys.exit(2)
        partial = argv[i + 1]
        del argv[i:i + 2]
    report_only = "--report-only" in argv
    args = [a for a in argv if a != "--report-only"]
    if len(args) != 1:
        print("Usage: check-coverage-thresholds.py <merged-cobertura.xml> [--report-only | --partial-engines <list>]",
              file=sys.stderr)
        sys.exit(2)
    main(args[0], report_only, partial)
