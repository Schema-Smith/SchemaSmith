#!/usr/bin/env python3
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""Which integration fixtures a change reaches, on which engine's bands, for scripts/run-changed-tests.sh.

  plan BASE OUT        print what changed since BASE (working tree included) and what is not run here, and write
                       OUT/<engine>.fixtures (project, tab, fixture) for each engine with something to run
  filter FIXTURES BIN  one line per project: its test assembly under BIN, a tab, the test filter for its fixtures
  bands ENGINE         the engine's oldest and newest band, as image:tag, of scripts/ci_matrix.py's lines on stdin and the
                       bands scripts/run-floor-sweep.sh adds to them
  result FIXTURES EXIT LABEL TRX...   the band's counts; exit 1 on a failure, or when a fixture had no test selected
  unrun FIXTURES TRX...   exit 1 naming each fixture that ran no test on any of the bands whose results these are
  selftest

The fixtures are read from the sources as Schema/Schema.UnitTests/IntegrationFixtures.cs reads them.
"""
import os
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# The test category of each engine scripts/ci_matrix.py knows.
ENGINES = {"postgres": "PostgreSQL", "mysql": "MySQL", "mariadb": "MariaDb", "sqlserver": "SqlServer"}

# Fixtures that skip themselves on an ordinary band, and the script that gives them the server they need.
LEGS_BY_CATEGORY = [
    (re.compile(r"DisposableServer"), "scripts/run-server-settings-legs.sh"),
    (re.compile(r"DataDirectory\Z"), "scripts/run-datadir-sweep.sh"),
    (re.compile(r"Encryption\Z"), "scripts/run-encryption-sweep.sh"),
]
LEGS_BY_NAME = [
    (re.compile(r"\.GenuineOldBinary\.|\.GenuineSql2008EmitGuardCert"), "scripts/run-genuine-sweep.sh"),
    (re.compile(r"\.IntegrationTests\.FileStream\."), "scripts/run-filestream-leg.sh"),
    (re.compile(r"\.MySQL\.EncryptionQuenchTests\Z"), "scripts/run-encryption-sweep.sh"),
]

# Strings are matched whole, so a ';' or ']' in a message ends nothing, and a comment is consumed, so an attribute
# quoted in one does not count.
ATTRIBUTE = r'\[(?:"(?:[^"\\]|\\.)*"|\[[^\]]*\]|[^"\[\]])*\]'
SECTIONS = r'(?:(?://[^\r\n]*|\#[^\r\n]*|' + ATTRIBUTE + r')\s*)'
CLASS = re.compile(r'^[ \t]*(?P<sections>' + SECTIONS + r'*)(?:public|internal)\s+'
                   r'(?P<modifiers>(?:(?:sealed|abstract|static|partial)\s+)*)class\s+(?P<name>\w+)'
                   r'(?:<[^>\r\n]*>)?\s*(?:\([^)]*\))?\s*(?::\s*(?P<base>[\w.]+))?', re.M)
MEMBER = re.compile(SECTIONS + r'*')
SECTION = re.compile(r'//[^\r\n]*|\#[^\r\n]*|(' + ATTRIBUTE + r')')
NAMESPACE = re.compile(r'^\s*namespace\s+([\w.]+)', re.M)
USING = re.compile(r'^\s*using\s+([\w.]+)\s*;', re.M)
CATEGORY = re.compile(r'\bCategory\(\s*"(\w+)"\s*\)')
TEST = re.compile(r'^[ \t]*(?=\[\s*(?:Test|TestCase|TestCaseSource)\b)', re.M)
IN_SECTION = r'^\[\s*(?:\w+(?:\(.*?\))?\s*,\s*)*'
EXPLICIT = re.compile(IN_SECTION + r'Explicit\b', re.S)
SET_UP = re.compile(IN_SECTION + r'SetUpFixture\b', re.S)
WITH_ARGUMENTS = re.compile(IN_SECTION + r'TestFixture(?:Source)?\s*\(', re.S)


def attributes(sections):
    return [m.group(1) for m in SECTION.finditer(sections) if m.group(1)]


def explicit_tests(body):
    """For each test, whether it is [Explicit] itself. Reading starts at the test attribute, never at any '[': one inside
    a JSON literal would pair with a ']' far below and swallow the tests between."""
    for m in TEST.finditer(body):
        above = []
        for line in reversed(body[:m.start()].splitlines()):
            if not line.lstrip().startswith(("[", "//")):
                break
            above.append(line)
        yield any(EXPLICIT.search(a) for a in attributes("\n".join(above) + "\n" + MEMBER.match(body, m.end()).group(0)))


class Class:
    def __init__(self, path, namespace, usings, match, body):
        own = attributes(match.group("sections"))
        modifiers = match.group("modifiers").split()
        self.file, self.project = path, path.split("/")[1]
        self.namespace, self.usings, self.name = namespace, usings, match.group("name")
        self.base = (match.group("base") or "").split(".")[-1]
        self.runs = "abstract" not in modifiers and "static" not in modifiers
        self.explicit = any(EXPLICIT.search(a) for a in own)
        self.set_up = any(SET_UP.search(a) for a in own)
        self.with_arguments = any(WITH_ARGUMENTS.search(a) for a in own)
        self.categories = {c for a in own for c in CATEGORY.findall(a)}
        # A fixture whose every test is [Explicit] runs nothing unless it is named.
        self.tests = list(explicit_tests(body))


class Fixture:
    def __init__(self, chain, outer):
        self.name, self.project = f"{chain[0].namespace}.{chain[0].name}", chain[0].project
        self.files = {c.file for c in chain}
        self.categories = set().union(*(c.categories for c in chain + outer))
        self.explicit = any(c.explicit for c in chain) or all(t for c in chain for t in c.tests)
        self.with_arguments = any(c.with_arguments for c in chain)

    def engines(self):
        return [e for e, category in ENGINES.items() if category in self.categories]

    def not_run_here(self):
        """The reason and the leg that runs it, or None when an ordinary band does."""
        for pattern, leg in LEGS_BY_CATEGORY:
            if any(pattern.match(c) for c in self.categories):
                return f"needs its own server: {leg}"
        for pattern, leg in LEGS_BY_NAME:
            if pattern.search(self.name):
                return f"needs its own server: {leg}"
        if self.explicit:
            return "[Explicit]: no leg runs it, run it by name"
        if not self.engines():
            return "no engine category, so no band: scripts/run-gate.sh"
        return None


def classes(path, text):
    namespace = NAMESPACE.search(text)
    usings = USING.findall(text)
    found = list(CLASS.finditer(text))
    ends = [m.start() for m in found[1:]] + [len(text)]
    return [Class(path, namespace.group(1) if namespace else "", usings, m, text[m.end():end]) for m, end in zip(found, ends)]


def resolve(all_classes):
    """The classes NUnit runs: concrete, with a test of their own or an inherited one."""
    by_name = defaultdict(list)
    for c in all_classes:
        by_name[c.name].append(c)

    def base_of(c):
        candidates = by_name.get(c.base, []) if c.base else []
        return (next((b for b in candidates if b.namespace == c.namespace), None)
                or next((b for b in candidates if b.namespace in c.usings), None)
                or (candidates[0] if len(candidates) == 1 else None))

    fixtures = []
    for c in all_classes:
        chain, b = [], c if c.runs else None
        while b is not None and b not in chain:
            chain.append(b)
            b = base_of(b)
        if any(x.tests for x in chain):
            # NUnit gives a set-up fixture's categories to every test in its namespace and below.
            outer = [s for s in all_classes if s.set_up and s.project == c.project
                     and (c.namespace + ".").startswith(s.namespace + ".")]
            fixtures.append(Fixture(chain, outer))
    return fixtures


def is_integration_source(path):
    parts = path.split("/")
    return len(parts) >= 3 and parts[1].endswith(".IntegrationTests") and path.endswith(".cs")


def git(*args):
    done = subprocess.run(["git", "-c", "core.quotePath=false", *args], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")
    if done.returncode != 0:
        raise SystemExit(f"changed_tests: git {' '.join(args)} failed: {done.stderr.strip()}")
    return done.stdout.splitlines()


def read_sources():
    paths = git("ls-files", "--cached", "--others", "--exclude-standard", "--", "*.cs")
    found = []
    for path in sorted({p for p in paths if is_integration_source(p) and os.path.exists(os.path.join(ROOT, p))}):
        with open(os.path.join(ROOT, path), encoding="utf-8-sig") as f:
            found += classes(path, f.read())
    return found


def select(changed, fixtures):
    """The fixtures the changed files declare or are a base of, and the changed files that are neither."""
    reached = [f for f in fixtures if f.files & changed]
    return reached, sorted(changed - set().union(*(f.files for f in reached)))


def plan(base, out):
    changed = {p for p in git("diff", "--name-only", "--no-renames", base, "--") + git("ls-files", "--others", "--exclude-standard")
               if is_integration_source(p)}
    deleted = sorted(p for p in changed if not os.path.exists(os.path.join(ROOT, p)))
    fixtures = resolve(read_sources())
    reached, helpers = select(changed - set(deleted), fixtures)
    print(f"{len(changed)} integration test source file(s) changed since {base[:12]}.")
    for path in deleted:
        print(f"  deleted, nothing to run: {path}")
    for path in helpers:
        print(f"  reaches every fixture; not narrowed: {path}")
    by_engine = defaultdict(list)
    for f in sorted(reached, key=lambda f: f.name):
        reason = f.not_run_here()
        if reason:
            print(f"  not run here: {f.name} -- {reason}")
            continue
        for engine in f.engines():
            by_engine[engine].append(f)
    for engine, selected in by_engine.items():
        print(f"  {ENGINES[engine]}: {len(selected)} fixture(s)")
        for f in selected:
            print(f"    {f.name}")
        with open(os.path.join(out, engine + ".fixtures"), "w", encoding="utf-8", newline="\n") as target:
            target.writelines(f"{f.project}\t{f.name}\t{'arguments' if f.with_arguments else ''}\n" for f in selected)


def read_fixtures(path):
    with open(path, encoding="utf-8") as f:
        return [line.rstrip("\n").split("\t") for line in f]


def filters(rows):
    by_project = defaultdict(list)
    for project, name, arguments in rows:
        # The '.' ends the class name, so DriftTests does not select DriftTestsForViews; a fixture with arguments has
        # them there instead.
        by_project[project].append(f"FullyQualifiedName~{name}.")
        if arguments:
            by_project[project].append(f"FullyQualifiedName~{name}\\(")
    return {project: "|".join(terms) for project, terms in by_project.items()}


def version_key(tag):
    """Orders tags by version. A tag that names a whole line (5.7) is that line's newest patch, so it sorts after 5.7.16."""
    if tag == "latest":
        return [float("inf")]
    numbers = [int(n) for n in re.match(r"\d+(?:\.\d+)*", tag).group(0).split(".")]
    return numbers + [float("inf")] * (4 - len(numbers))


def ends(tags):
    ordered = sorted(tags, key=version_key)
    return ordered[:1] if len(ordered) == 1 else [ordered[0], ordered[-1]]


def floor_bands(engine, text):
    """The image:tag pairs of the engine in run-floor-sweep.sh's band list, whose patch floors CI's matrix does not name."""
    return re.findall(r"^\s*'?\"?[\w-]+:(" + engine + r"):([\w.-]+):\d+:", text, re.M)


def outcomes_in(trx_files):
    """How many tests of each fixture ran, skipped themselves and failed."""
    ran, skipped, failed = Counter(), Counter(), Counter()
    ns = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
    for path in trx_files:
        root = ET.parse(path).getroot()
        owner = {t.get("id"): t.find(ns + "TestMethod").get("className") for t in root.iter(ns + "UnitTest")}
        for r in root.iter(ns + "UnitTestResult"):
            fixture = owner[r.get("testId")].split("(")[0]
            outcome = r.get("outcome")
            if outcome == "NotExecuted":
                skipped[fixture] += 1
            else:
                ran[fixture] += 1
                if outcome != "Passed":
                    failed[fixture] += 1
    return ran, skipped, failed


def unrun(rows, trx_files):
    ran, _, _ = outcomes_in(trx_files)
    never = [name for _, name, _ in rows if not ran[name]]
    for name in never:
        print(f"    {name}: ran no test on either band -- FAIL")
    return 1 if never else 0


def result(rows, sweep_exit, label, trx_files):
    ran, skipped, failed = outcomes_in(trx_files)
    problems = [f"{name}: {failed[name]} failed" for name in sorted(failed)]
    for _, name, _ in rows:
        if not ran[name] and not skipped[name]:
            problems.append(f"{name}: no test was selected")
    # A fixture for a feature this version lacks skips itself here; unrun() fails one that does so on both bands.
    notes = [f"{name}: all {skipped[name]} skipped themselves" for _, name, _ in rows if skipped[name] and not ran[name]]
    if sweep_exit != 0 and not problems:
        problems.append(f"the sweep script failed (exit {sweep_exit}); its log says why")
    total_failed = sum(failed.values())
    print(f"{label}: {sum(ran.values()) - total_failed} passed, {total_failed} failed, {sum(skipped.values())} skipped"
          f" -- {'FAIL' if problems else 'ok'}")
    for problem in problems + notes:
        print(f"    {problem}")
    return 1 if problems else 0


def selftest():
    a = "Tool/Tool.IntegrationTests/"
    sources = {
        a + "Shared/Shape.cs": 'namespace T.Shared;\npublic abstract class ShapeShared\n{\n    [Test]\n    public void A() { }\n}\n',
        a + "Shared/Middle.cs": 'using T.Shared;\nnamespace T.Middle;\npublic abstract class Middle : ShapeShared { }\n',
        a + "PostgreSQL/Shape.cs": 'using T.Middle;\nnamespace T.PostgreSQL;\n[Category("PostgreSQL")]\n[TestFixture]\npublic class ShapeTests : Middle.Middle { }\n',
        a + "MySQL/FixtureSetup.cs": 'namespace T.MySQL;\n[SetUpFixture]\n[Category("MySQL")]\npublic class FixtureSetup { }\n',
        a + "MySQL/Shape.cs": 'using T.Shared;\nnamespace T.MySQL.Deep;\npublic class ShapeTests : ShapeShared { }\n',
        a + "SqlServer/Two.cs": 'namespace T.SqlServer;\n// [Explicit] quoted in a comment\n[Category("SqlServer")]\n[TestFixture("a;]", 1)]\npublic class OneTests\n{\n    [Test]\n'
                                '    public void A() { }\n    [Test, Explicit("x")]\n    public void B() { }\n}\n[Category("SqlServer")]\npublic class TwoTests\n{\n    [Test]\n'
                                '    [Explicit("by hand")]\n    public void A() { }\n}\n',
        a + "SqlServer/Json.cs": 'namespace T.SqlServer;\n[Category("SqlServer")]\npublic class JsonTests\n{\n    const string J = $$"""\n        [{\n'
                                 '            "Name": "[{{t}}]", "Columns": [ { "Name": "[Id]" } ]\n        }]\n        """;\n    [Explicit("x")]\n    [Test]\n'
                                 '    public void A() { }\n    [Test]\n    public void B() { }\n}\n',
        a + "GenuineOldBinary/Old.cs": 'namespace T.GenuineOldBinary;\n[Explicit("old")]\npublic class OldTests\n{\n    [TestCase(1)]\n    public void A(int i) { }\n}\n',
        a + "Settings.cs": 'namespace T;\n[Category("MariaDb"), Category("DisposableServerMariaDb")]\npublic class SettingsTests\n{\n    [Test]\n    public void A() { }\n}\n',
        a + "TestHelper.cs": 'namespace T;\npublic static class TestHelper { }\n',
    }
    fixtures = resolve([c for path, text in sources.items() for c in classes(path, text)])
    wrong = []

    def check(what, got, want):
        if got != want:
            wrong.append(f"{what}: {got}, expected {want}")

    def reached(*files):
        found, helpers = select({a + f for f in files}, fixtures)
        run = {f"{f.name}@{e}" for f in found if not f.not_run_here() for e in f.engines()}
        return run, {f.name for f in found if f.not_run_here()}, [h[len(a):] for h in helpers]

    pg, my = "T.PostgreSQL.ShapeTests@postgres", "T.MySQL.Deep.ShapeTests@mysql"
    check("a fixture's own file", reached("PostgreSQL/Shape.cs"), ({pg}, set(), []))
    check("a base class reaches every fixture under it", reached("Shared/Shape.cs"), ({pg, my}, set(), []))
    check("a base class in the middle", reached("Shared/Middle.cs"), ({pg}, set(), []))
    check("[Explicit] on a fixture's every test, not on one", reached("SqlServer/Two.cs"), ({"T.SqlServer.OneTests@sqlserver"}, {"T.SqlServer.TwoTests"}, []))
    check("tests below a JSON literal", reached("SqlServer/Json.cs"), ({"T.SqlServer.JsonTests@sqlserver"}, set(), []))
    check("fixtures that need their own server", reached("GenuineOldBinary/Old.cs", "Settings.cs"), (set(), {"T.GenuineOldBinary.OldTests", "T.SettingsTests"}, []))
    check("helpers and set-up fixtures", reached("TestHelper.cs", "MySQL/FixtureSetup.cs"), (set(), set(), ["MySQL/FixtureSetup.cs", "TestHelper.cs"]))
    check("the filter ends the class name", filters([["P", "N.A", ""], ["P", "N.B", "arguments"]]),
          {"P": "FullyQualifiedName~N.A.|FullyQualifiedName~N.B.|FullyQualifiedName~N.B\\("})
    check("bands sort by number, a line's tag after its patches", ends(["9.7", "26", "5.7", "5.7.16", "8.0"]), ["5.7.16", "26"])
    check("latest is the newest", ends(["latest", "10.2", "9"]), ["9", "latest"])
    check("a SQL Server tag", ends(["2025-CU10-ubuntu-24.04", "2017-CU31-GDR19-ubuntu-18.04"]), ["2017-CU31-GDR19-ubuntu-18.04", "2025-CU10-ubuntu-24.04"])
    with open(os.path.join(ROOT, "scripts", "run-floor-sweep.sh"), encoding="utf-8") as f:
        sweep = f.read()
    for engine in ("postgres", "mysql", "mariadb"):
        check(f"run-floor-sweep.sh's {engine} bands are read", bool(floor_bands(engine, sweep)), True)
    for leg in {leg for _, leg in LEGS_BY_CATEGORY + LEGS_BY_NAME}:
        check(f"{leg} exists", os.path.exists(os.path.join(ROOT, leg)), True)

    def judged(outcomes, sweep_exit=0, command=result):
        with tempfile.TemporaryDirectory() as tmp:
            path = os.path.join(tmp, "r.trx")
            tests = "".join(f'<UnitTest id="{i}"><TestMethod className="N.A(1)" /></UnitTest>' for i in range(len(outcomes)))
            results = "".join(f'<UnitTestResult testId="{i}" outcome="{o}" />' for i, o in enumerate(outcomes))
            with open(path, "w", encoding="utf-8") as f:
                f.write(f'<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">{tests}{results}</TestRun>')
            stdout, sys.stdout = sys.stdout, open(os.devnull, "w", encoding="utf-8")
            try:
                return command([["P", "N.A", "arguments"]], sweep_exit, "band", [path])
            finally:
                sys.stdout.close()
                sys.stdout = stdout

    check("a pass", judged(["Passed", "NotExecuted"]), 0)
    check("a failed test", judged(["Passed", "Failed"]), 1)
    check("every test skipped on one band", judged(["NotExecuted"]), 0)
    check("every test skipped on both bands", judged(["NotExecuted"], command=lambda rows, _, __, files: unrun(rows, files * 2)), 1)
    check("run on one band of two", judged(["Passed", "NotExecuted"], command=lambda rows, _, __, files: unrun(rows, files * 2)), 0)
    check("no test selected", judged([]), 1)
    check("a failed sweep whose tests passed", judged(["Passed"], 1), 1)
    print("\n".join(wrong) or "selftest passed", file=sys.stderr if wrong else sys.stdout)
    return 1 if wrong else 0


def main(argv):
    # The shell scripts read these lines, and Windows' \r\n would leave a \r in the last field.
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    command, args = (argv[1], argv[2:]) if len(argv) > 1 else ("", [])
    if command == "plan" and len(args) == 2:
        plan(*args)
        return 0
    if command == "filter" and len(args) == 2:
        for project, tests in filters(read_fixtures(args[0])).items():
            print(f"{args[1]}/{project}/{project}.dll\t{tests}")
        return 0
    if command == "bands" and len(args) == 1:
        images = {tag: image for image, tag in (line.rstrip("\n").split("\t")[:2] for line in sys.stdin)}
        with open(os.path.join(ROOT, "scripts", "run-floor-sweep.sh"), encoding="utf-8") as f:
            images.update({tag: image for image, tag in floor_bands(args[0], f.read())})
        for tag in ends(images):
            print(f"{images[tag]}:{tag}")
        return 0
    if command == "result" and len(args) >= 3:
        return result(read_fixtures(args[0]), int(args[1]), args[2], args[3:])
    if command == "unrun" and args:
        return unrun(read_fixtures(args[0]), args[1:])
    if command == "selftest":
        return selftest()
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
