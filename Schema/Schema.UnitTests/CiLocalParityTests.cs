// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The local sweeps are the check run before a push, so they must run what CI runs: every leg, set up the way CI sets it
/// up. Both drifted before anyone looked: a MySQL 5.7.22 grant that passed through a client inside the server container
/// failed through CI's, and PostgreSQL bands ran at 100 connections where CI runs 2000.
/// </summary>
[TestFixture]
public class CiLocalParityTests
{
    private static string Read(params string[] parts) => File.ReadAllText(Path.Join([RepoSources.Root, .. parts]));

    private static string[] Legs(string engine)
    {
        var (exit, output) = CiTestedPathsTests.Python(Path.Join(RepoSources.Root, "scripts", "ci_matrix.py"), engine);
        Assert.That(exit, Is.EqualTo(0), $"ci_matrix.py {engine}: {output}");
        return output.Split('\n', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);
    }

    [Test]
    public void TheMatrixReader_EndsEachLineWithANewlineAlone()
    {
        var (exit, output) = CiTestedPathsTests.Python(Path.Join(RepoSources.Root, "scripts", "ci_matrix.py"), "sqlserver");
        Assert.That(exit, Is.EqualTo(0), $"ci_matrix.py sqlserver: {output}");
        Assert.That(output, Does.Not.Contain('\r'),
            "a carriage return ends up in the last field, the SQL Server band's collation, and the server refuses it as invalid");
    }

    // A runner image preinstalls a newer SDK, and with no global.json dotnet runs the newest one it finds.
    [Test]
    public void TheSdk_IsTheOneTheWorkflowInstalls()
    {
        var installs = Regex.Match(Read(".github", "workflows", "continuous-integration.yml"), @"DOTNET_VERSION: '(\d+\.\d+)\.x'").Groups[1].Value;
        var pinned = Regex.Match(Read("global.json"), "\"version\": \"(\\d+\\.\\d+)\\.\\d+\"").Groups[1].Value;
        Assert.Multiple(() =>
        {
            Assert.That(installs, Is.Not.Empty, "read the workflow's DOTNET_VERSION");
            Assert.That(pinned, Is.EqualTo(installs), "global.json's SDK");
            Assert.That(Read("global.json"), Does.Contain("\"rollForward\": \"latestFeature\""), "any later SDK of that .NET version, and none of the next");
        });
    }

    // A check that runs only on a pull request says nothing to a branch that has none open for weeks. Each workflow names
    // the local file that runs its check and the text that does it, or why nothing local can.
    private static readonly System.Collections.Generic.Dictionary<string, (string File, string Runs, string WhyNot)> PullRequestWorkflows = new()
    {
        ["action-selftest.yml"] = ("scripts/pretest.py", "\"action/tests/run-tests.sh\"", null),
        ["ci-doc-contract.yml"] = ("scripts/run-suite-processes.sh", "dotnet test", null),
        ["ci-docs-only-companion.yml"] = (null, null, "reports the required checks as passed when a change is outside what CI tests; it checks nothing itself"),
        ["codeql.yml"] = (null, null, "GitHub's own analysis, uploaded to the repository's security page"),
        ["continuous-integration.yml"] = ("scripts/run-suite-processes.sh", "dotnet test", null),
        ["copyright-header-check.yml"] = ("scripts/pretest.py", "copyright_headers", null),
        ["docker-selftest.yml"] = ("scripts/pretest.py", "\"packaging/docker/tests/run-tests.sh\"", null),
        ["install-script-selftest.yml"] = ("scripts/pretest.py", "\"packaging/install/tests/run-tests.sh\"", null),
        ["release-scripts-selftest.yml"] = ("scripts/pretest.py", "\"scripts/release-gate/tests/run-tests.sh\"", null),
        ["validate-demo-schemas.yml"] = ("scripts/pretest.py", "validate-demo-schemas.mjs", null)
    };

    [Test]
    public void EveryPullRequestWorkflow_HasALocalStep_OrAReasonForNone()
    {
        var workflows = Directory.GetFiles(Path.Join(RepoSources.Root, ".github", "workflows"), "*.yml")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"^\s+pull_request(_target)?:", RegexOptions.Multiline)).Select(Path.GetFileName).ToArray();
        Assert.That(workflows, Is.EquivalentTo(PullRequestWorkflows.Keys), "add a workflow with the local step that runs its check, or why there is none");
        Assert.Multiple(() =>
        {
            foreach (var (workflow, (file, runs, whyNot)) in PullRequestWorkflows)
                if (file == null) Assert.That(whyNot, Is.Not.Empty, workflow);
                else Assert.That(Read(file.Split('/')), Does.Contain(runs), $"{file} no longer runs {workflow}'s check");
        });
    }

    [TestCase("sqlserver", 4)]
    [TestCase("postgres", 8)]
    [TestCase("mysql", 7)]
    [TestCase("mariadb", 6)]
    [TestCase("lctn1", 2)]
    public void TheMatrixReader_FindsEveryLegCiRunsOnMain(string engine, int legs) =>
        Assert.That(Legs(engine), Has.Length.EqualTo(legs),
            "the count CI runs on a merge to main; change it here only when continuous-integration.yml's matrix changes");

    [TestCase("postgres")]
    [TestCase("mysql")]
    [TestCase("mariadb")]
    public void EveryLegCiRunsOnMain_HasAFloorSweepBand(string engine)
    {
        var bands = Regex.Matches(Read("scripts", "run-floor-sweep.sh"), "^\\s*\"[^\":]+:([^\":]+):([^\":]+):\\d+:\\w+\"", RegexOptions.Multiline)
            .Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}").ToHashSet();
        Assert.That(bands, Has.Count.GreaterThan(10), "read the floor sweep's bands");
        var missing = Legs(engine).Select(l => l.Split('\t')).Select(f => $"{f[0]}:{f[1]}").Where(l => !bands.Contains(l));
        Assert.That(missing, Is.Empty, "a CI leg no local band runs");
    }

    [Test]
    public void EveryLowerCaseTableNamesLegCiRunsOnMain_IsALegTheLocalScriptRuns()
    {
        var run = Regex.Match(Read("scripts", "run-lctn1-legs.sh"), @"run-linux-leg\.sh ([^\r\n]+)").Groups[1].Value.Split(' ');
        var defined = Regex.Matches(Read("scripts", "run-linux-leg.sh"), @"^\s*(\w+lctn1)\)\s+image='([^']+)';\s+category='(\w+)'", RegexOptions.Multiline)
            .Where(m => run.Contains(m.Groups[1].Value)).Select(m => $"{m.Groups[2].Value}:{m.Groups[3].Value}").ToHashSet();
        Assert.That(defined, Has.Count.GreaterThan(0), "read the lctn1 legs run-lctn1-legs.sh runs");
        var missing = Legs("lctn1").Select(l => l.Split('\t')).Select(f => $"{f[0]}:{f[1]}:{f[2]}").Where(l => !defined.Contains(l));
        Assert.That(missing, Is.Empty, "a lower_case_table_names=1 leg CI runs and run-lctn1-legs.sh does not");
    }

    [Test]
    public void EachEnginesSetup_IsOneScript_ThatCiAndTheLocalSweepsBothRun()
    {
        var workflow = Read(".github", "workflows", "continuous-integration.yml");
        var floor = Read("scripts", "run-floor-sweep.sh");
        var linux = Read("scripts", "run-linux-leg.sh");
        var bands = Read("scripts", "run-modern-band-sweep.sh");
        Assert.Multiple(() =>
        {
            Assert.That(Regex.Matches(workflow, @"bash scripts/ci-mysql-family-setup\.sh ").Count, Is.EqualTo(3), "the MySQL, MariaDB and lctn1 jobs");
            Assert.That(workflow, Does.Contain("bash scripts/ci-postgres-setup.sh "));
            Assert.That(workflow, Does.Contain("bash scripts/ci-sqlserver-setup.sh "));
            foreach (var (name, text) in new[] { ("the workflow", workflow), ("run-floor-sweep.sh", floor), ("run-linux-leg.sh", linux), ("run-modern-band-sweep.sh", bands) })
                Assert.That(text, Does.Not.Contain("GRANT ALL").And.Not.Contain("ALTER LOGIN").And.Not.Contain("ALTER SYSTEM"),
                    $"{name} has its own copy of a setup step");
            Assert.That(floor, Does.Contain("ci_mysql_family_setup ").And.Contain("ci_postgres_setup "));
            Assert.That(linux, Does.Contain("ci_mysql_family_setup "));
            Assert.That(bands, Does.Contain("ci_sqlserver_setup ").And.Contain("scripts/ci_matrix.py sqlserver"));
        });
    }
}
