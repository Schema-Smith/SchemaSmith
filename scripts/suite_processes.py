# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""Plans and checks the integration-test processes that scripts/run-suite-processes.sh runs.

  plan   --dump D --project P --processes SqlServer=4,... [--engines ...] [--timing DIR] --out PLAN.json
  check  --plan PLAN.json --results DIR
  leftover-names NAME...   (reads names on stdin when none are given) prints the names shaped like a test database
  start-times --results DIR --out FILE   every test case's start and end, seconds, result, file and name, by start
  outcomes --results DIR --root DIR      beside the last green run: each test that was inconclusive or warned, that is gone, or
                       whose result changed; every new test goes to new-tests.txt in the results folder

The test list comes from NUnit's discovery dump (NUnit.DumpXmlTestDiscovery), so the plan knows every test case and
its categories without an engine. Each engine's fixtures are dealt to its processes longest first, by the summed test
time the newest earlier NUnit result that ran them recorded; a fixture with no recorded time is dealt round-robin by
name. A process runs its fixtures through a filter, and its NUnit result must hold exactly the tests the plan gave it:
a short count is a failure whatever the exit code says, because a filter that selects nothing reads as a pass.
"""
import argparse
import glob
import json
import os
import re
import statistics
import sys
import xml.etree.ElementTree as ET

ENGINES = ("SqlServer", "PostgreSQL", "MySQL", "MariaDb")
OTHER = "Other"
# A fixture in this category sets a server global that breaks tests which never touch it, so it runs in a process that
# starts when its engine's other processes have ended (ServerGlobalGuard).
ALONE = "ServerGlobal"
# The globals the integration tests set and restore. A setter that is killed leaves its value behind, so the runner reads
# these around each engine's processes. ServerGlobalGuardUseTests compares the list with the tests.
SERVER_GLOBALS = ("connect_timeout", "explicit_defaults_for_timestamp", "innodb_file_per_table", "innodb_force_primary_key",
                  "log_bin_trust_function_creators", "mysql56_temporal_format", "sql_mode")
# A run that passed leaves this file in its results folder; later runs compare their times with it.
GREEN = "green"
# A fixture is named when it took this many times as long as the unchanged ones suggest, and this many seconds more.
GROWN, GROWN_SECONDS = 1.2, 2.0
LISTED = 15
# Windows refuses a command line past 32,767 characters; the filter is one argument of it.
MAX_FILTER = 30000

# The names the fixtures' own stale sweeps treat as test databases (MySQL and MariaDb FixtureSetup, and
# TestDatabaseDrop.IsGeneratedTestDatabaseName for SQL Server); suite_processes_test.py compares these texts with theirs.
TEST_DATABASE_SHAPES = (
    r"^(TestMain|TestSecondary)_Test_[0-9]{8}_",
    r"^(TestMain|TestSecondary)_MariaTest_[0-9]{8}_",
    r"_[Tt]est_[0-9]{8}_[0-9]{6}_[0-9a-fA-F]{8}$",
    r"^[A-Za-z][A-Za-z0-9]*_(?=[0-9a-f]*[a-f])[0-9a-f]{8,32}$",
)


def fixture_class(fullname):
    """A parameterized fixture's instances share one class; the class is what a process is given."""
    return fullname.split("(", 1)[0]


def read_dump(path):
    """Returns {(engine, fixture class): test-case count} for every test case in the assembly."""
    return read_cases(path)[0]


def read_cases(path):
    """read_dump's counts, and the fixture classes in the ALONE category."""
    root = ET.parse(path).getroot()
    run = root.find("test-run") if root.tag != "test-run" else root
    counts = {}
    alone = set()

    def walk(node, categories, fixture):
        categories = set(categories)
        props = node.find("properties")
        if props is not None:
            categories |= {p.get("value") for p in props.findall("property") if p.get("name") == "Category"}
        if node.tag == "test-suite" and node.get("type") == "TestFixture":
            fixture = fixture_class(node.get("fullname"))
        if node.tag == "test-case":
            engines = [e for e in ENGINES if e in categories]
            if len(engines) > 1:
                raise ValueError(f"{node.get('fullname')} is in more than one engine category: {engines}")
            key = (engines[0] if engines else OTHER, fixture or fixture_class(node.get("classname") or ""))
            counts[key] = counts.get(key, 0) + 1
            if ALONE in categories:
                alone.add(key[1])
            return
        for child in node:
            if child.tag in ("test-suite", "test-case"):
                walk(child, categories, fixture)

    walk(run, set(), None)
    return counts, alone


def read_timing(xml_paths):
    """Summed test-case seconds per fixture class, from NUnit result XML files. The fixture is the enclosing TestFixture
    suite: a test inherited from a shared base class names the base in its classname, not the engine's fixture."""
    seconds = {}

    def walk(node, fixture):
        if node.tag == "test-suite" and node.get("type") == "TestFixture":
            fixture = fixture_class(node.get("fullname"))
        if node.tag == "test-case":
            cls = fixture or fixture_class(node.get("classname") or "")
            seconds[cls] = seconds.get(cls, 0.0) + float(node.get("duration") or 0)
            return
        for child in node:
            if child.tag in ("test-suite", "test-case"):
                walk(child, fixture)

    for path in xml_paths:
        walk(ET.parse(path).getroot(), None)
    return seconds


def recorded_times(results_root, project):
    """({fixture class: seconds}, result folders used, newest first). Each fixture takes its time from the newest earlier
    run that ran it: the newest run may be a unit gate or one engine's, which says nothing about the other fixtures."""
    found = []
    for pattern in (f"{results_root}/gate/*/nunit/{project}.xml", f"{results_root}/suite-processes/*/nunit/{project}.*.xml"):
        found += glob.glob(pattern)
    seconds, used = {}, []
    for folder in sorted({os.path.dirname(p) for p in found}, key=os.path.getmtime, reverse=True):
        times = read_timing(p for p in found if os.path.dirname(p) == folder)
        new = {f: s for f, s in times.items() if f not in seconds}
        if new:
            seconds.update(new)
            used.append(folder)
    return seconds, used


def deal(fixtures, processes, seconds):
    """Longest first onto the least-loaded process; fixtures with no recorded time go round-robin by name after."""
    bins = [{"fixtures": [], "seconds": 0.0, "tests": 0} for _ in range(processes)]
    timed = sorted((f for f in fixtures if f[0] in seconds), key=lambda f: (-seconds[f[0]], f[0]))
    for name, count in timed:
        target = min(bins, key=lambda b: (b["seconds"], b["tests"]))
        target["fixtures"].append(name)
        target["seconds"] += seconds[name]
        target["tests"] += count
    untimed = sorted(f for f in fixtures if f[0] not in seconds)
    for i, (name, count) in enumerate(untimed):
        target = bins[i % processes]
        target["fixtures"].append(name)
        target["tests"] += count
    return [b for b in bins if b["fixtures"]]


def escape(name):
    return name.replace("(", "\\(").replace(")", "\\)")


def bin_filter(engine, fixtures):
    """A fixture's tests are 'Class.Method' or, for a parameterized fixture, 'Class(args).Method'."""
    clauses = []
    for name in fixtures:
        clauses += [f"FullyQualifiedName~{escape(name)}.", f"FullyQualifiedName~{escape(name)}\\("]
    category = (f"TestCategory={engine}" if engine != OTHER
                else "&".join(f"TestCategory!={e}" for e in ENGINES))
    text = f"{category}&({'|'.join(clauses)})"
    if len(text) > MAX_FILTER:
        raise ValueError(f"{engine}: a filter of {len(text)} characters is past {MAX_FILTER}; give it more processes")
    return text


def plan(counts, processes, engines, seconds, alone=frozenset()):
    """The processes. One engine's ALONE fixtures get one of their own, marked to start after its others end; an engine
    with one process keeps them in it, where [NonParallelizable] is enough."""
    out = []

    def add(engine, name, b, after):
        out.append({"engine": engine, "name": name, "tests": b["tests"], "seconds": round(b["seconds"], 1), "after_others": after,
                    "fixtures": b["fixtures"], "filter": bin_filter(engine, b["fixtures"])})

    # Tests in no engine's category run only in a full run, as run-gate.sh's engine filter leaves them out too.
    for engine in list(engines) + ([OTHER] if set(engines) == set(ENGINES) else []):
        fixtures = [(f, n) for (e, f), n in counts.items() if e == engine]
        if not fixtures:
            continue
        last = [f for f in fixtures if f[0] in alone] if processes.get(engine, 1) > 1 else []
        beside = [f for f in fixtures if f not in last]
        for i, b in enumerate(deal(beside, processes.get(engine, 1), seconds), 1):
            add(engine, f"{engine}.{i}", b, False)
        for b in deal(last, 1, seconds):
            add(engine, f"{engine}.{ALONE}", b, True)
    return out


def check(plan_doc, xml_by_bin):
    """Each process must have run exactly the tests its bin holds; returns the problems found, none when it did."""
    problems = []
    seen = {}
    for b in plan_doc["bins"]:
        path = xml_by_bin.get(b["name"])
        if not path or not os.path.exists(path):
            problems.append(f"{b['name']}: no NUnit result")
            continue
        cases = [c.get("fullname") for c in ET.parse(path).getroot().iter("test-case")]
        if len(cases) != b["tests"]:
            problems.append(f"{b['name']}: {len(cases)} tests ran, the plan gave it {b['tests']}")
        # Two test cases may share a display name inside one fixture, in discovery too: the count above covers those.
        for c in dict.fromkeys(cases):
            if c in seen:
                problems.append(f"{c} ran in {seen[c]} and in {b['name']}")
            seen[c] = b["name"]
    expected = sum(b["tests"] for b in plan_doc["bins"])
    if expected != plan_doc["discovered"]:
        problems.append(f"the bins hold {expected} tests; discovery found {plan_doc['discovered']}")
    return problems


def changed_globals(before, after):
    """Compares two readings of 'name<TAB>value' lines; returns a line for each variable whose value differs."""
    was, now = ({k: v for k, _, v in (line.strip().partition("\t") for line in text.splitlines()) if k} for text in (before, after))
    return [f"{name} was {was.get(name, 'absent')}, is {now.get(name, 'absent')}"
            for name in sorted(was.keys() | now.keys()) if was.get(name) != now.get(name)]


def read_groups(results):
    """{(project, engine): {fixture class: {test: seconds}}} from a run's nunit/<project>.<engine>.<process>.xml files."""
    groups = {}

    def walk(node, fixture, fixtures):
        if node.tag == "test-suite" and node.get("type") == "TestFixture":
            fixture = fixture_class(node.get("fullname"))
        if node.tag == "test-case":
            tests = fixtures.setdefault(fixture or fixture_class(node.get("classname") or ""), {})
            name = node.get("fullname")
            tests[name] = tests.get(name, 0.0) + float(node.get("duration") or 0)
            return
        for child in node:
            if child.tag in ("test-suite", "test-case"):
                walk(child, fixture, fixtures)

    for path in glob.glob(os.path.join(results, "nunit", "*.xml")):
        name = os.path.basename(path)[:-len(".xml")].rsplit(".", 2)
        if len(name) == 3 and name[1] in ENGINES + (OTHER,):
            walk(ET.parse(path).getroot(), None, groups.setdefault((name[0], name[1]), {}))
    return groups


def read_walls(results):
    """{(project, engine): seconds}; an engine's process that waits for its others adds to it."""
    walls = {}
    path = os.path.join(results, "walls.tsv")
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                project, engine, seconds = line.rstrip("\n").split("\t")
                walls[(project, engine)] = walls.get((project, engine), 0) + int(seconds)
    return walls


def compare_group(now, before):
    """The two runs of one group: summed seconds, how much longer its unchanged fixtures took, the tests only this run
    has, and each fixture that grew by more than GROWN beyond what the unchanged ones did and more than nine in ten of them."""
    total = lambda tests: sum(tests.values())
    both = [f for f in now if f in before]
    same = [total(now[f]) / total(before[f]) for f in both if now[f].keys() == before[f].keys() and total(before[f]) >= 1]
    yardstick = statistics.median(same) if same else 1.0
    tenths = statistics.quantiles(same, n=10, method="inclusive") if len(same) > 1 else [yardstick]
    known = {t for tests in before.values() for t in tests}
    new = sorted(((s, t) for tests in now.values() for t, s in tests.items() if t not in known), reverse=True)
    grown = sorted(((total(now[f]), total(before[f]), f) for f in both
                    if total(now[f]) - total(before[f]) >= GROWN_SECONDS and total(now[f]) > total(before[f]) * max(yardstick * GROWN, tenths[-1])), reverse=True)
    return {"now": sum(map(total, now.values())), "before": sum(map(total, before.values())), "yardstick": yardstick, "spread": (tenths[0], tenths[-1]),
            "unchanged": len(same), "new": new, "grown": grown}


def compare_lines(results, root):
    """This run's groups beside the newest earlier green run that ran them. Information: a slower group fails nothing."""
    mine = os.path.basename(os.path.normpath(results))
    green = sorted((os.path.dirname(p) for p in glob.glob(os.path.join(root, "*", GREEN)) if os.path.basename(os.path.dirname(p)) < mine), reverse=True)
    earlier = [(os.path.basename(d), read_groups(d), read_walls(d)) for d in green[:5]]
    walls = read_walls(results)
    for key, now in sorted(read_groups(results).items()):
        wall = walls.get(key, "?")  # engines that ran together have one wall between them
        name = f"{key[0]} {key[1]}"
        found = next((e for e in earlier if key in e[1]), None)
        if not found:
            yield f"{name}: wall {wall} s, tests {sum(sum(t.values()) for t in now.values()):.0f} s; no earlier green run has it"
            continue
        c = compare_group(now, found[1][key])
        yield (f"{name}: wall {wall} s (was {found[2].get(key, '?')}), tests {c['now']:.0f} s (was {c['before']:.0f}) in {found[0]}; "
               f"{c['unchanged']} unchanged fixtures took {c['yardstick']:.2f} times as long"
               f" (most of them {c['spread'][0]:.2f} to {c['spread'][1]:.2f})")
        if c["new"]:
            yield f"  {len(c['new'])} new tests, {sum(s for s, _ in c['new']):.1f} s"
            yield from (f"    {s:7.1f} s  {t}" for s, t in c["new"][:LISTED])
        if c["grown"]:
            yield f"  {len(c['grown'])} fixtures grew more than nine in ten of the unchanged ones; one run is a hint, not a result"
            yield from (f"    {n:7.1f} s  was {b:.1f}  {f}" for n, b, f in c["grown"][:LISTED])


def start_times(xml_paths):
    rows = []
    for path in xml_paths:
        source = os.path.splitext(os.path.basename(path))[0]
        for case in ET.parse(path).getroot().iter("test-case"):
            rows.append((case.get("start-time") or "", case.get("end-time") or "", case.get("duration") or "",
                         case.get("result") or "", source, case.get("fullname") or ""))
    return sorted(rows)


def read_outcomes(tsv):
    """{test name: results}, from the start-times file; a test that ran in more than one process has each of its results."""
    outcomes = {}
    with open(tsv, encoding="utf-8") as f:
        next(f, None)
        for line in f:
            _, _, _, result, _, test = line.rstrip("\n").split("\t", 5)
            outcomes.setdefault(test, set()).add(result)
    return {test: ", ".join(sorted(results)) for test, results in outcomes.items()}


def outcome_lines(now, before):
    """What a count hides. before is None when there is no earlier green run."""
    odd = sorted((r, t) for t, r in now.items() if "Inconclusive" in r or "Warning" in r)
    yield f"{len(odd)} tests inconclusive or with a warning"
    yield from (f"  {r}  {t}" for r, t in odd)
    if before is None:
        return
    for title, lines in ((" tests with another result", sorted(f"{before[t]} -> {r}  {t}" for t, r in now.items() if t in before and before[t] != r)),
                         (" tests gone", sorted(f"was {r}  {t}" for t, r in before.items() if t not in now)),
                         (" tests new", None)):
        if lines is None:
            yield f"{sum(t not in before for t in now)}{title}"
        else:
            yield f"{len(lines)}{title}"
            yield from (f"  {line}" for line in lines)


def is_test_database(name):
    return any(re.search(shape, name) for shape in TEST_DATABASE_SHAPES)


def parse_processes(text):
    result = {}
    for part in filter(None, (text or "").split(",")):
        engine, _, n = part.partition("=")
        if engine not in ENGINES or not n.isdigit() or int(n) < 1:
            raise ValueError(f"bad process count '{part}'; use e.g. SqlServer=4,PostgreSQL=4")
        result[engine] = int(n)
    return result


def pick_projects(wanted, known):
    """The known project folders whose names are wanted, in the known order; all of them when nothing is named."""
    names = [w.strip() for w in (wanted or "").split(",") if w.strip()]
    unknown = [n for n in names if n not in [k.rsplit("/", 1)[-1] for k in known]]
    if unknown or (wanted and not names):
        raise ValueError(f"no integration project named '{', '.join(unknown) or wanted}'; use "
                         + ", ".join(k.rsplit("/", 1)[-1] for k in known))
    return [k for k in known if not names or k.rsplit("/", 1)[-1] in names]


def solution_root(folder):
    """The nearest folder at or above this one that holds SchemaSmith.sln, or None. Tests find the packages and documents
    they read by the same walk from their own binary, so a process copy without one fails dozens of tests one by one."""
    folder = os.path.abspath(folder)
    while not os.path.isfile(os.path.join(folder, "SchemaSmith.sln")):
        parent = os.path.dirname(folder)
        if parent == folder:
            return None
        folder = parent
    return folder


def summary_lines(lines, totals=True, message_lines=3):
    """What a dotnet test console log says of its failures: each failed test with the first lines of its message, a failed
    one-time teardown, and the totals line."""
    left, reading = 0, False
    for line in lines:
        line = line.rstrip("\r\n")
        if line.startswith("  Failed ") or re.match(r"(One|)TearDown (failed|:)", line):
            left = message_lines if line.startswith("  Failed ") else 0
            reading = False
            yield line
        elif re.match(r"(Passed|Failed)!", line):
            left = 0
            if totals:
                yield line
        elif left and line.strip() == "Error Message:":
            reading = True
        elif left and reading:
            if line.strip() == "Stack Trace:":
                left = 0
            elif line.strip():
                yield "      " + line.strip()[:240]
                left -= 1


def main(argv):
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("plan")
    p.add_argument("--dump", required=True)
    p.add_argument("--project", required=True)
    p.add_argument("--processes", default="SqlServer=4,PostgreSQL=4,MySQL=4,MariaDb=4")
    p.add_argument("--engines", default=",".join(ENGINES))
    p.add_argument("--timing-root", default="TestResults")
    p.add_argument("--out", required=True)
    c = sub.add_parser("check")
    c.add_argument("--plan", required=True)
    c.add_argument("--results", required=True)
    t = sub.add_parser("start-times")
    t.add_argument("--results", required=True)
    t.add_argument("--out", required=True)
    bl = sub.add_parser("bins")
    bl.add_argument("--plan", required=True)
    bl.add_argument("--when", choices=("beside", "after"), required=True)
    sub.add_parser("globals-sql")
    gc = sub.add_parser("globals-changed")
    gc.add_argument("--before", required=True)
    gc.add_argument("--after", required=True)
    co = sub.add_parser("compare")
    co.add_argument("--results", required=True)
    co.add_argument("--root", required=True)
    oc = sub.add_parser("outcomes")
    oc.add_argument("--results", required=True)
    oc.add_argument("--root", required=True)
    fl = sub.add_parser("filter")
    fl.add_argument("--plan", required=True)
    fl.add_argument("--bin", required=True)
    pp = sub.add_parser("projects")
    pp.add_argument("--wanted", default="")
    pp.add_argument("known", nargs="+")
    su = sub.add_parser("summary")
    su.add_argument("--failures-only", action="store_true")
    n = sub.add_parser("leftover-names")
    n.add_argument("names", nargs="*")
    sr = sub.add_parser("solution-root")
    sr.add_argument("--dir", required=True)
    args = parser.parse_args(argv)

    if args.command == "plan":
        engines = [e for e in args.engines.split(",") if e]
        counts, alone = read_cases(args.dump)
        seconds, timing = recorded_times(args.timing_root, args.project)
        bins = plan(counts, parse_processes(args.processes), engines, seconds, alone)
        doc = {"project": args.project, "discovered": sum(n for (e, _), n in counts.items() if e in engines or (e == OTHER and set(engines) == set(ENGINES))),
               "timing": timing, "bins": bins}
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump(doc, f, indent=1)
        print(f"{args.project}: {doc['discovered']} tests in {len(bins)} processes; times from "
              f"{', '.join(timing) if timing else 'none (round-robin)'}")
        for b in bins:
            print(f"  {b['name']}: {b['tests']} tests, {len(b['fixtures'])} fixtures, {b['seconds']} s recorded")
        return 0
    if args.command == "check":
        with open(args.plan, encoding="utf-8") as f:
            doc = json.load(f)
        xml = {b["name"]: os.path.join(args.results, f"{doc['project']}.{b['name']}.xml") for b in doc["bins"]}
        problems = check(doc, xml)
        for line in problems:
            print(f"COUNT CHECK: {doc['project']}: {line}")
        return 1 if problems else 0
    if args.command in ("bins", "filter"):
        with open(args.plan, encoding="utf-8") as f:
            bins = json.load(f)["bins"]
        if args.command == "bins":
            for b in bins:
                if b["after_others"] == (args.when == "after"):
                    print(b["engine"], b["name"])
            return 0
        match = [b["filter"] for b in bins if b["name"] == args.bin]
        if not match:
            print(f"no bin named '{args.bin}' in {args.plan}", file=sys.stderr)
            return 1
        print(match[0])
        return 0
    if args.command == "solution-root":
        root = solution_root(args.dir)
        if root is None:
            print(f"{args.dir} is not inside a clone: no SchemaSmith.sln in it or above it. Tests run from a copy there cannot find "
                  "the packages and documents they read; put the results folder inside the clone, under TestResults.", file=sys.stderr)
            return 1
        print(root)
        return 0
    if args.command == "globals-sql":
        print("SHOW GLOBAL VARIABLES WHERE Variable_name IN (" + ", ".join(f"'{g}'" for g in SERVER_GLOBALS) + ")")
        return 0
    if args.command == "globals-changed":
        with open(args.before, encoding="utf-8") as b, open(args.after, encoding="utf-8") as a:
            changed = changed_globals(b.read(), a.read())
        for line in changed:
            print(line)
        return 1 if changed else 0
    if args.command == "summary":
        sys.stdin.reconfigure(encoding="utf-8", errors="replace")
        sys.stdout.reconfigure(encoding="utf-8")
        for line in summary_lines(sys.stdin, totals=not args.failures_only):
            print(line, flush=True)
        return 0
    if args.command == "projects":
        try:
            print("\n".join(pick_projects(args.wanted, args.known)))
        except ValueError as e:
            print(f"SUITE_PROJECTS: {e}", file=sys.stderr)
            return 1
        return 0
    if args.command == "compare":
        for line in compare_lines(args.results, args.root):
            print(line)
        return 0
    if args.command == "outcomes":
        file = "per-test-start-times.tsv"
        mine = os.path.basename(os.path.normpath(args.results))
        green = sorted(d for d in (os.path.dirname(p) for p in glob.glob(os.path.join(args.root, "*", GREEN)))
                       if os.path.basename(d) < mine and os.path.exists(os.path.join(d, file)))
        now, before = read_outcomes(os.path.join(args.results, file)), read_outcomes(os.path.join(green[-1], file)) if green else None
        print(f"beside {os.path.basename(green[-1])}" if green else "no earlier green run to compare with")
        for line in outcome_lines(now, before):
            print(line)
        with open(os.path.join(args.results, "new-tests.txt"), "w", encoding="utf-8") as f:
            f.writelines(f"{t}\n" for t in sorted(now) if before is not None and t not in before)
        return 0
    if args.command == "start-times":
        rows = start_times(sorted(glob.glob(os.path.join(args.results, "*.xml"))))
        with open(args.out, "w", encoding="utf-8") as f:
            f.write("start_utc\tend_utc\tseconds\tresult\tfile\ttest\n")
            f.writelines("\t".join(r) + "\n" for r in rows)
        print(f"{len(rows)} test cases: {args.out}")
        return 0
    names = args.names or [line.strip() for line in sys.stdin if line.strip()]
    for name in names:
        if is_test_database(name):
            print(name)
    return 0


if __name__ == "__main__":
    # The shell reads these lines into names and filters: Windows' default CRLF would leave a carriage return in each.
    # UTF-8, because a test name can hold characters the Windows console code page lacks.
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    sys.exit(main(sys.argv[1:]))
