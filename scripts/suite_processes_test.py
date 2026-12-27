# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""Unit tests for scripts/suite_processes.py; run-suite-processes.sh runs them before it plans anything.

  python -B scripts/suite_processes_test.py
"""
import json
import os
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import suite_processes as sp  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

DUMP = """<?xml version="1.0" encoding="utf-8"?>
<NUnitXml><test-run id='0' testcasecount='6'>
 <test-suite type='Assembly' fullname='A.dll'>
  <test-suite type='TestSuite' fullname='A'>
   <test-suite type='TestFixture' fullname='A.MySQL.DriftTests'>
    <properties><property name='Category' value='MySQL' /></properties>
    <test-case fullname='A.MySQL.DriftTests.One' classname='A.MySQL.DriftTests' />
    <test-case fullname='A.MySQL.DriftTests.Two' classname='A.MySQL.DriftTests' />
   </test-suite>
   <test-suite type='ParameterizedFixture' fullname='A.SqlServer.TurkishTests'>
    <properties><property name='Category' value='SqlServer' /></properties>
    <test-suite type='TestFixture' fullname='A.SqlServer.TurkishTests(Json)'>
     <test-case fullname='A.SqlServer.TurkishTests(Json).Deploys' classname='A.SqlServer.TurkishTests' />
    </test-suite>
    <test-suite type='TestFixture' fullname='A.SqlServer.TurkishTests(Xml)'>
     <test-case fullname='A.SqlServer.TurkishTests(Xml).Deploys' classname='A.SqlServer.TurkishTests' />
    </test-suite>
   </test-suite>
   <test-suite type='TestFixture' fullname='A.ConfigTests'>
    <test-case fullname='A.ConfigTests.Reads' classname='A.ConfigTests' />
    <test-case fullname='A.ConfigTests.Writes' classname='A.ConfigTests'>
     <properties><property name='Category' value='MySQL' /></properties>
    </test-case>
   </test-suite>
  </test-suite>
 </test-suite>
</test-run></NUnitXml>"""


def write(directory, name, text):
    path = os.path.join(directory, name)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)
    return path


def result_xml(*fullnames):
    cases = "".join(f"<test-case fullname='{n}' classname='{n.rsplit('.', 1)[0]}' duration='1.0' />" for n in fullnames)
    return f"<test-run>{cases}</test-run>"


class ReadDump(unittest.TestCase):
    def test_counts_each_test_case_under_its_engine_and_fixture_class(self):
        with tempfile.TemporaryDirectory() as d:
            counts = sp.read_dump(write(d, "dump.xml", DUMP))
        self.assertEqual(counts, {("MySQL", "A.MySQL.DriftTests"): 2,
                                  ("SqlServer", "A.SqlServer.TurkishTests"): 2,
                                  ("Other", "A.ConfigTests"): 1,
                                  ("MySQL", "A.ConfigTests"): 1})

    def test_a_test_case_in_two_engines_is_refused(self):
        two = DUMP.replace("<test-case fullname='A.MySQL.DriftTests.One' classname='A.MySQL.DriftTests' />",
                           "<test-case fullname='A.MySQL.DriftTests.One' classname='A.MySQL.DriftTests'>"
                           "<properties><property name='Category' value='MariaDb' /></properties></test-case>")
        with tempfile.TemporaryDirectory() as d:
            with self.assertRaisesRegex(ValueError, "more than one engine"):
                sp.read_dump(write(d, "dump.xml", two))


class ReadTiming(unittest.TestCase):
    def test_an_inherited_test_counts_for_the_engine_fixture_that_ran_it_not_its_base(self):
        xml = ("<test-run><test-suite type='TestFixture' fullname='A.MySQL.DriftTests'>"
               "<test-case fullname='A.MySQL.DriftTests.One' classname='A.Shared.DriftSharedTests' duration='2.5' />"
               "<test-case fullname='A.MySQL.DriftTests.Two' classname='A.Shared.DriftSharedTests' duration='1.5' />"
               "</test-suite></test-run>")
        with tempfile.TemporaryDirectory() as d:
            self.assertEqual(sp.read_timing([write(d, "r.xml", xml)]), {"A.MySQL.DriftTests": 4.0})


class RecordedTimes(unittest.TestCase):
    def test_a_newer_run_of_a_few_fixtures_keeps_the_older_runs_times_for_the_rest(self):
        def run(root, name, when, **seconds):
            folder = os.path.join(root, "gate", name, "nunit")
            os.makedirs(folder)
            write(folder, "P.xml", "<test-run>" + "".join(
                f"<test-suite type='TestFixture' fullname='A.{f}'><test-case fullname='A.{f}.One' duration='{s}' /></test-suite>"
                for f, s in seconds.items()) + "</test-run>")
            os.utime(folder, (when, when))

        with tempfile.TemporaryDirectory() as d:
            run(d, "full", 1000, Slow=90.0, Quick=2.0)
            run(d, "unit-only", 2000, Quick=1.0)
            seconds, sources = sp.recorded_times(d, "P")
        self.assertEqual(seconds, {"A.Slow": 90.0, "A.Quick": 1.0})
        self.assertEqual([os.path.basename(os.path.dirname(s)) for s in sources], ["unit-only", "full"])

    def test_no_earlier_run_gives_no_times(self):
        with tempfile.TemporaryDirectory() as d:
            self.assertEqual(sp.recorded_times(d, "P"), ({}, []))


class Deal(unittest.TestCase):
    def test_longest_first_onto_the_least_loaded_process(self):
        fixtures = [("a", 1), ("b", 1), ("c", 1), ("d", 1)]
        bins = sp.deal(fixtures, 2, {"a": 10.0, "b": 6.0, "c": 5.0, "d": 1.0})
        self.assertEqual(sorted(sorted(b["fixtures"]) for b in bins), [["a", "d"], ["b", "c"]])

    def test_every_fixture_lands_in_exactly_one_process_with_or_without_times(self):
        fixtures = [(f"f{i}", i + 1) for i in range(9)]
        bins = sp.deal(fixtures, 4, {"f0": 3.0, "f5": 1.0})
        dealt = [f for b in bins for f in b["fixtures"]]
        self.assertEqual(sorted(dealt), sorted(f for f, _ in fixtures))
        self.assertEqual(sum(b["tests"] for b in bins), sum(n for _, n in fixtures))

    def test_no_empty_process_when_fixtures_are_fewer_than_processes(self):
        self.assertEqual(len(sp.deal([("only", 3)], 4, {})), 1)


class Filter(unittest.TestCase):
    def test_both_plain_and_parameterized_forms_are_selected_and_parentheses_escaped(self):
        text = sp.bin_filter("SqlServer", ["A.SqlServer.TurkishTests"])
        self.assertEqual(text, "TestCategory=SqlServer&(FullyQualifiedName~A.SqlServer.TurkishTests."
                               "|FullyQualifiedName~A.SqlServer.TurkishTests\\()")
        self.assertNotIn("~A.SqlServer.TurkishTests(", text, "an unescaped ( makes the adapter select nothing")

    def test_no_engine_process_excludes_every_engine(self):
        text = sp.bin_filter("Other", ["A.ConfigTests"])
        for engine in sp.ENGINES:
            self.assertIn(f"TestCategory!={engine}", text)

    def test_a_filter_too_long_for_a_command_line_is_refused(self):
        with self.assertRaisesRegex(ValueError, "past"):
            sp.bin_filter("MySQL", [f"A.MySQL.Fixture{i:05d}Tests" for i in range(500)])


class Plan(unittest.TestCase):
    COUNTS = {("MySQL", "A.MySQL.DriftTests"): 2, ("SqlServer", "A.SqlServer.TurkishTests"): 2, ("Other", "A.ConfigTests"): 1}

    def test_a_full_run_includes_the_tests_in_no_engine(self):
        bins = sp.plan(self.COUNTS, {"MySQL": 2}, list(sp.ENGINES), {})
        self.assertEqual(sorted(b["engine"] for b in bins), ["MySQL", "Other", "SqlServer"])

    def test_an_engine_subset_leaves_out_other_engines_and_the_no_engine_tests(self):
        bins = sp.plan(self.COUNTS, {}, ["MySQL"], {})
        self.assertEqual([b["engine"] for b in bins], ["MySQL"])

    GLOBALS = {("MySQL", "A.MySQL.DriftTests"): 2, ("MySQL", "A.MySQL.OtherTests"): 1, ("MySQL", "A.MySQL.GlobalTests"): 3}

    def test_a_fixture_that_must_be_alone_is_in_no_process_that_runs_beside_another(self):
        bins = sp.plan(self.GLOBALS, {"MySQL": 2}, ["MySQL"], {"A.MySQL.GlobalTests": 99.0}, {"A.MySQL.GlobalTests"})
        self.assertEqual([(b["name"], b["fixtures"], b["tests"]) for b in bins if b["after_others"]],
                         [("MySQL.ServerGlobal", ["A.MySQL.GlobalTests"], 3)])
        self.assertNotIn("A.MySQL.GlobalTests", [f for b in bins if not b["after_others"] for f in b["fixtures"]])
        self.assertEqual(sum(b["tests"] for b in bins), 6)

    def test_one_process_keeps_it_with_the_others(self):
        bins = sp.plan(self.GLOBALS, {"MySQL": 1}, ["MySQL"], {}, {"A.MySQL.GlobalTests"})
        self.assertEqual([(b["name"], b["tests"], b["after_others"]) for b in bins], [("MySQL.1", 6, False)])

    def test_the_category_is_read_from_the_dump(self):
        marked = DUMP.replace("<property name='Category' value='MySQL' /></properties>\n    <test-case fullname='A.MySQL",
                              "<property name='Category' value='MySQL' /><property name='Category' value='ServerGlobal' /></properties>\n    <test-case fullname='A.MySQL")
        with tempfile.TemporaryDirectory() as d:
            self.assertEqual(sp.read_cases(write(d, "dump.xml", DUMP))[1], set())
            self.assertEqual(sp.read_cases(write(d, "marked.xml", marked))[1], {"A.MySQL.DriftTests"})


class ServerGlobals(unittest.TestCase):
    def test_a_value_a_killed_setter_left_is_named(self):
        self.assertEqual(sp.changed_globals("connect_timeout\t10\ninnodb_force_primary_key\tOFF\n", "connect_timeout\t10\r\ninnodb_force_primary_key\tON\r\n"),
                         ["innodb_force_primary_key was OFF, is ON"])

    def test_equal_readings_and_a_missing_variable(self):
        self.assertEqual(sp.changed_globals("a\t1\n", "a\t1\r\n"), [])
        self.assertEqual(sp.changed_globals("a\t1\n", ""), ["a was 1, is absent"])


class Compare(unittest.TestCase):
    def run_of(self, root, name, fixtures, wall=None, green=False):
        folder = os.path.join(root, name)
        os.makedirs(os.path.join(folder, "nunit"))
        write(os.path.join(folder, "nunit"), "P.IntegrationTests.MySQL.1.xml", "<test-run>" + "".join(
            f"<test-suite type='TestFixture' fullname='{f}'>" + "".join(f"<test-case fullname='{f}.{t}' duration='{s}' />" for t, s in tests.items()) + "</test-suite>"
            for f, tests in fixtures.items()) + "</test-run>")
        if wall:
            write(folder, "walls.tsv", "".join(f"P.IntegrationTests\tMySQL\t{w}\n" for w in wall))
        if green:
            write(folder, sp.GREEN, "")
        return folder

    BEFORE = {"A.One": {"T": 10}, "A.Two": {"T": 10}, "A.Three": {"T": 10}, "A.Grew": {"T": 10}}

    def test_a_fixture_is_measured_against_the_unchanged_ones_not_the_clock(self):
        # Everything took 1.5 times as long, so the machine was slower; one fixture took three times as long.
        now = {"A.One": {"T": 15}, "A.Two": {"T": 15}, "A.Three": {"T": 15}, "A.Grew": {"T": 30}}
        c = sp.compare_group(now, self.BEFORE)
        self.assertEqual((c["yardstick"], c["grown"]), (1.5, [(30, 10, "A.Grew")]))

    def test_the_yardsticks_spread_is_the_middle_of_its_fixtures(self):
        # Ten unchanged fixtures took 1.0 to 1.9 times as long: one in ten lies below the first figure, one above the second.
        before = {f"A.F{i}": {"T": 10} for i in range(10)}
        now = {f"A.F{i}": {"T": 10 + i} for i in range(10)}
        self.assertEqual([round(r, 2) for r in sp.compare_group(now, before)["spread"]], [1.09, 1.81])

    def test_a_fixture_within_the_unchanged_ones_spread_is_not_named(self):
        before = {f"F{i}": {"T": 100.0} for i in range(20)}
        now = {f"F{i}": {"T": 100.0 if i < 14 else 180.0} for i in range(20)}
        self.assertEqual(sp.compare_group(now, before)["grown"], [])
        now["F19"] = {"T": 300.0}
        self.assertEqual([f for _, _, f in sp.compare_group(now, before)["grown"]], ["F19"])

    def test_new_tests_are_named_and_their_fixture_is_no_yardstick(self):
        now = {**self.BEFORE, "A.One": {"T": 10, "New": 40}}
        c = sp.compare_group(now, self.BEFORE)
        self.assertEqual((c["new"], c["yardstick"], c["unchanged"]), ([(40, "New")], 1.0, 3))

    def test_the_newest_earlier_green_run_is_used_and_walls_of_one_engine_add_up(self):
        with tempfile.TemporaryDirectory() as root:
            self.run_of(root, "20260101-000000", self.BEFORE, [70], green=True)
            self.run_of(root, "20260102-000000", self.BEFORE, [80, 10], green=True)
            self.run_of(root, "20260103-000000", self.BEFORE, [1])
            me = self.run_of(root, "20260104-000000", self.BEFORE, [100, 5], green=True)
            self.run_of(root, "20260105-000000", self.BEFORE, [2], green=True)
            self.assertEqual(list(sp.compare_lines(me, root)),
                             ["P.IntegrationTests MySQL: wall 105 s (was 90), tests 40 s (was 40) in 20260102-000000; 4 unchanged fixtures took 1.00 times as long (most of them 1.00 to 1.00)"])

    def test_without_an_earlier_green_run_the_times_are_still_printed(self):
        with tempfile.TemporaryDirectory() as root:
            me = self.run_of(root, "20260104-000000", self.BEFORE, [100])
            self.assertEqual(list(sp.compare_lines(me, root)), ["P.IntegrationTests MySQL: wall 100 s, tests 40 s; no earlier green run has it"])


class Check(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.doc = {"project": "P", "discovered": 3, "bins": [
            {"name": "MySQL.1", "tests": 2}, {"name": "MySQL.2", "tests": 1}]}

    def paths(self, first, second):
        return {"MySQL.1": write(self.dir, "1.xml", result_xml(*first)), "MySQL.2": write(self.dir, "2.xml", result_xml(*second))}

    def test_exact_counts_pass(self):
        self.assertEqual(sp.check(self.doc, self.paths(["A.a.x", "A.a.y"], ["A.b.z"])), [])

    def test_a_process_that_ran_nothing_fails(self):
        problems = sp.check(self.doc, self.paths(["A.a.x", "A.a.y"], []))
        self.assertTrue(any("0 tests ran, the plan gave it 1" in p for p in problems), problems)

    def test_a_missing_result_fails(self):
        paths = self.paths(["A.a.x", "A.a.y"], ["A.b.z"])
        os.remove(paths["MySQL.2"])
        self.assertTrue(any("no NUnit result" in p for p in sp.check(self.doc, paths)))

    def test_a_test_run_twice_fails(self):
        problems = sp.check(self.doc, self.paths(["A.a.x", "A.a.y"], ["A.a.x"]))
        self.assertTrue(any("ran in MySQL.1 and in MySQL.2" in p for p in problems), problems)

    def test_two_cases_sharing_a_name_in_one_process_pass_when_the_plan_counts_both(self):
        self.assertEqual(sp.check(self.doc, self.paths(["A.a.x", "A.a.x"], ["A.b.z"])), [])

    def test_bins_that_do_not_add_up_to_discovery_fail(self):
        self.doc["discovered"] = 4
        problems = sp.check(self.doc, self.paths(["A.a.x", "A.a.y"], ["A.b.z"]))
        self.assertTrue(any("discovery found 4" in p for p in problems), problems)


class ShellOutput(unittest.TestCase):
    """The runner reads these lines into bash variables; a carriage return in one breaks the lookup or the login."""

    def run_cli(self, *args, stdin=b""):
        import subprocess
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "suite_processes.py")
        done = subprocess.run([sys.executable, "-B", script, *args], input=stdin, capture_output=True, check=False)
        self.assertEqual(done.returncode, 0, done.stderr)
        return done.stdout

    def test_bins_and_filters_print_no_carriage_return(self):
        doc = {"project": "P", "discovered": 1, "timing": [],
               "bins": [{"engine": "MariaDb", "name": "MariaDb.1", "tests": 1, "seconds": 0, "after_others": False, "fixtures": ["A.B"], "filter": "TestCategory=MariaDb"},
                        {"engine": "MariaDb", "name": "MariaDb.ServerGlobal", "tests": 1, "seconds": 0, "after_others": True, "fixtures": ["A.C"], "filter": "x"}]}
        with tempfile.TemporaryDirectory() as d:
            plan = write(d, "p.plan.json", json.dumps(doc))
            self.assertEqual(self.run_cli("bins", "--plan", plan, "--when", "beside"), b"MariaDb MariaDb.1\n")
            self.assertEqual(self.run_cli("bins", "--plan", plan, "--when", "after"), b"MariaDb MariaDb.ServerGlobal\n")
            self.assertEqual(self.run_cli("filter", "--plan", plan, "--bin", "MariaDb.1"), b"TestCategory=MariaDb\n")

    def test_a_crlf_database_list_still_finds_the_test_database_by_its_plain_name(self):
        self.assertEqual(self.run_cli("leftover-names", stdin=b"TestMain\r\nTestMain_Test_20261222_171749_21b8a722\r\n"),
                         b"TestMain_Test_20261222_171749_21b8a722\n")


class TestDatabaseShapes(unittest.TestCase):
    def test_each_shape_is_the_text_a_fixture_sweep_uses(self):
        sources = ""
        for rel in ("Schema/Schema.IntegrationTests/MySQL/FixtureSetup.cs", "Schema/Schema.IntegrationTests/MariaDb/FixtureSetup.cs",
                    "Schema/Schema.IntegrationTests/SqlServer/TestDatabaseDrop.cs"):
            with open(os.path.join(ROOT, rel), encoding="utf-8-sig") as f:
                sources += f.read()
        for shape in sp.TEST_DATABASE_SHAPES:
            self.assertIn(shape, sources, f"{shape} is not a shape any fixture sweep uses")

    def test_names(self):
        self.assertTrue(sp.is_test_database("TestMain_Test_20261222_112128_4ab754e8"))
        # A two-part prefix is outside every sweep's shape, so the runner's end check compares whole lists as well.
        self.assertFalse(sp.is_test_database("ttdb_c100_8858ac2e"))
        self.assertTrue(sp.is_test_database("ftprot_0827a32f4c0e4"))
        self.assertFalse(sp.is_test_database("TestMain"))
        self.assertFalse(sp.is_test_database("Archive_20240101"))


class StartTimes(unittest.TestCase):
    def test_rows_come_out_in_start_order_naming_their_file(self):
        with tempfile.TemporaryDirectory() as d:
            a = write(d, "P.MySQL.1.xml", "<test-run><test-case fullname='A.x' start-time='2026-12-22 10:00:02Z' "
                                          "end-time='2026-12-22 10:00:03Z' duration='1' result='Passed' /></test-run>")
            b = write(d, "P.MySQL.2.xml", "<test-run><test-case fullname='A.y' start-time='2026-12-22 10:00:01Z' "
                                          "end-time='2026-12-22 10:00:04Z' duration='3' result='Failed' /></test-run>")
            rows = sp.start_times([a, b])
        self.assertEqual([(r[4], r[5], r[3]) for r in rows], [("P.MySQL.2", "A.y", "Failed"), ("P.MySQL.1", "A.x", "Passed")])


class Projects(unittest.TestCase):
    KNOWN = ["Schema/Schema.IntegrationTests", "DataTongs/DataTongs.IntegrationTests"]

    def test_a_name_picks_its_folder_and_no_name_picks_all(self):
        self.assertEqual(sp.pick_projects("DataTongs.IntegrationTests", self.KNOWN), self.KNOWN[1:])
        self.assertEqual(sp.pick_projects("DataTongs.IntegrationTests, Schema.IntegrationTests", self.KNOWN), self.KNOWN)
        self.assertEqual(sp.pick_projects("", self.KNOWN), self.KNOWN)

    def test_an_unknown_name_is_refused_rather_than_running_nothing(self):
        for bad in ("DataTongs", "Schema.IntegrationTests,Nope", ","):
            with self.assertRaises(ValueError):
                sp.pick_projects(bad, self.KNOWN)


class ProcessCounts(unittest.TestCase):
    def test_parses_and_refuses(self):
        self.assertEqual(sp.parse_processes("SqlServer=4,MySQL=2"), {"SqlServer": 4, "MySQL": 2})
        for bad in ("Oracle=2", "MySQL=0", "MySQL=x"):
            with self.assertRaises(ValueError):
                sp.parse_processes(bad)


class SolutionRootTests(unittest.TestCase):
    def test_a_folder_inside_the_clone_finds_it_whether_or_not_it_exists_yet(self):
        inside = os.path.join(ROOT, "TestResults", "suite-processes", "not-made-yet", "bin")
        self.assertEqual(sp.solution_root(inside), ROOT)
        self.assertEqual(sp.main(["solution-root", "--dir", inside]), 0)

    def test_a_folder_outside_any_clone_is_refused(self):
        with tempfile.TemporaryDirectory() as outside:
            self.assertIsNone(sp.solution_root(outside))
            self.assertEqual(sp.main(["solution-root", "--dir", outside]), 1)


class SummaryLinesTests(unittest.TestCase):
    LOG = """  Passed Fine [1 ms]
  Failed AKeyIsKept(\"a\") [7 s]
  Error Message:
     Assert.That(IndexColumns(), Is.EqualTo(firstIndex))
  Expected: "pid"
  But was:  "pk2"
  ------------^

  Stack Trace:
     at X.Y() in Failed.cs:line 3
TearDown failed for test fixture A.B
Microsoft.Data.SqlClient.SqlException : deadlocked
Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2
"""

    def test_each_failure_is_shown_with_its_message_and_the_summary_last(self):
        self.assertEqual(list(sp.summary_lines(self.LOG.splitlines())), [
            '  Failed AKeyIsKept("a") [7 s]',
            "      Assert.That(IndexColumns(), Is.EqualTo(firstIndex))",
            '      Expected: "pid"',
            '      But was:  "pk2"',
            "TearDown failed for test fixture A.B",
            "Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2"])

    def test_a_long_message_is_cut_and_the_totals_can_be_left_out(self):
        log = ["  Failed T [1 s]", "  Error Message:", "   " + "x" * 500, "Failed!  - Failed: 1"]
        lines = list(sp.summary_lines(log, totals=False))
        self.assertEqual(len(lines), 2)
        self.assertLessEqual(len(lines[1]), 250)


class OutcomeTests(unittest.TestCase):
    # "28 more tests, all passed" was read from two totals, which cannot say that one test went and another came.
    def test_what_the_totals_hide_is_named(self):
        with tempfile.TemporaryDirectory() as root:
            for run, rows in (("1", ["Passed\tf\tstays", "Passed\tf\tgoes", "Inconclusive\tf\tturns"]),
                              ("2", ["Passed\tf\tstays", "Skipped\tf\tturns", "Warning\tf\tcomes", "Passed\tf\ttwice", "Skipped\tg\ttwice"])):
                os.mkdir(os.path.join(root, run))
                open(os.path.join(root, run, sp.GREEN), "w").close()
                with open(os.path.join(root, run, "per-test-start-times.tsv"), "w", encoding="utf-8") as f:
                    f.write("start_utc\tend_utc\tseconds\tresult\tfile\ttest\n" + "".join(f"s\te\t1\t{r}\n" for r in rows))
            now, before = (sp.read_outcomes(os.path.join(root, r, "per-test-start-times.tsv")) for r in ("2", "1"))
            self.assertEqual(list(sp.outcome_lines(now, before)), [
                "1 tests inconclusive or with a warning", "  Warning  comes",
                "1 tests with another result", "  Inconclusive -> Skipped  turns",
                "1 tests gone", "  was Passed  goes",
                "2 tests new"])
            self.assertEqual(now["twice"], "Passed, Skipped")
            self.assertEqual(list(sp.outcome_lines(now, None)), ["1 tests inconclusive or with a warning", "  Warning  comes"])
            self.assertEqual(sp.main(["outcomes", "--results", os.path.join(root, "2"), "--root", root]), 0)
            with open(os.path.join(root, "2", "new-tests.txt"), encoding="utf-8") as f:
                self.assertEqual(f.read().split(), ["comes", "twice"])

class PrintedNames(unittest.TestCase):
    # A full-width character in a test's name ended the comparison on a Windows console, after a gate that had passed.
    def test_a_name_the_console_code_page_lacks_is_printed(self):
        import subprocess
        name = "Deploys(\"\uff07\")"
        with tempfile.TemporaryDirectory() as root:
            for run, tests in (("1", ["stays"]), ("2", ["stays", name])):
                os.mkdir(os.path.join(root, run))
                open(os.path.join(root, run, sp.GREEN), "w").close()
                with open(os.path.join(root, run, "per-test-start-times.tsv"), "w", encoding="utf-8") as f:
                    f.write("start_utc\tend_utc\tseconds\tresult\tfile\ttest\n" + "".join(f"s\te\t1\tWarning\tf\t{t}\n" for t in tests))
            done = subprocess.run([sys.executable, "-B", os.path.join(ROOT, "scripts", "suite_processes.py"), "outcomes", "--results",
                                   os.path.join(root, "2"), "--root", root], capture_output=True, check=False,
                                  env={**os.environ, "PYTHONIOENCODING": "cp1252", "PYTHONUTF8": "0"})
        self.assertEqual(done.returncode, 0, done.stderr.decode("utf-8", "replace"))
        self.assertIn(name, done.stdout.decode("utf-8"))


if __name__ == "__main__":
    unittest.main(verbosity=1)
