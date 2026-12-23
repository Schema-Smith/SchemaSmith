// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace Schema.UnitTests;

/// <summary>
/// The integration suite runs as several processes per engine, so a test that sets a MySQL or MariaDB global needs
/// ServerGlobalGuard: [NonParallelizable] does not reach another process. The fixtures for throwaway servers are exempt;
/// each has its server to itself.
/// </summary>
[TestFixture]
public class ServerGlobalGuardUseTests
{
    private static readonly Regex SetGlobal = new(@"(?:^|["";])\s*SET\s+(?:GLOBAL\s+|PERSIST\s+|@@GLOBAL\.|@@PERSIST\.)(\w+)", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex Guarded = new(@"ServerGlobalGuard\.(Exclusive|Variable|Set)\([^;]*?""(\w+)""", RegexOptions.CultureInvariant);

    private static readonly Regex SetByTheGuard = new(@"ServerGlobalGuard\.Set\([^;]*?""(\w+)""", RegexOptions.CultureInvariant);

    private static readonly Regex Present = new(@"^\[assembly: (?:Schema\.IntegrationTests\.Shared\.)?ServerPresence\]", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // The guard is for MySQL and MariaDB only: no SQL Server or PostgreSQL test needs one while each has no server-wide
    // setting that a test changes and restores.
    private static readonly Regex SetForTheServer = new(
        @"\bsp_configure\b[^;""]*|\bALTER\s+SERVER\s+CONFIGURATION\b[^;""]*|\bDBCC\s+TRACE(?:ON|OFF)\s*\([^)]*-1\s*\)|\bALTER\s+DATABASE\s+\[?(?:master|model|msdb|tempdb)\b[^;""]*|\bALTER\s+SYSTEM\b[^;""]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Turned on where it is off and left on, so no test can take it from another.
    private const string LeftOnForEveryTest = "sp_configure 'contained database authentication', 1";

    // Enabling CDC writes job metadata in msdb, which every process on the server shares, and can deadlock with a sibling's
    // DROP DATABASE. A declaration in a package enables it as surely as a direct call.
    private static readonly Regex EnablesCdc = new(@"\bsp_cdc_enable_(?:db|table)\b|\bCdcTestDatabase\.Enable", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeclaresCdc = new(@"\bEnableCDC\\?""*\s*:\s*(?:true|1)\b|<EnableCDC>\s*(?:true|1)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] EnableCdcWithoutTheCategory =
    [
        "Schema/Schema.IntegrationTests/SqlServer/CdcTestDatabase.cs", // the helper itself
        "SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/FixtureSetup.cs" // every process sets its own database up, retrying a deadlock
    ];

    // Their databases have CDC off, so the declaration enables nothing.
    private static readonly string[] DeclareCdcWhereItIsOff =
    [
        "Schema/Schema.IntegrationTests/SqlServer/CdcDatabaseToggleTests.cs",
        "SchemaQuench/SchemaQuench.IntegrationTests/SqlServer/DeployPathTableFeatureTests.cs"
    ];

    private sealed record Setter(string File, string Variable, string Text);

    internal static bool IsUnguarded(string variable, string text) =>
        !Guarded.Matches(text).Any(m => m.Groups[2].Value.Equals(variable, StringComparison.OrdinalIgnoreCase));

    internal static bool LacksItsCategory(string text) =>
        text.Contains("ServerGlobalGuard.Exclusive(", StringComparison.Ordinal) && !RunsAlone(text);

    internal static bool CallsCdcEnable(string text) => CodeLines(text).Any(EnablesCdc.IsMatch);

    internal static bool DeclaresCdcOn(string text) => CodeLines(text).Any(DeclaresCdc.IsMatch);

    private static bool RunsAlone(string text) => text.Contains("[Category(\"ServerGlobal\")]", StringComparison.Ordinal);

    private static IEnumerable<string> CodeLines(string text) =>
        text.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));

    internal static IEnumerable<string> ServerSettingsIn(string text) =>
        CodeLines(text).SelectMany(line => SetForTheServer.Matches(line)).Select(m => m.Value.Trim());

    private static IEnumerable<(string File, string Text)> TestsOnASharedServer() =>
        RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (Path: path, File: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/')))
            .Where(f => f.File.Contains(".IntegrationTests/", StringComparison.Ordinal)
                        && !f.File.Contains("/ServerSettings/", StringComparison.Ordinal) && !f.File.Contains("/DisposableServer/", StringComparison.Ordinal))
            .Select(f => (f.File, Text: File.ReadAllText(f.Path)));

    private static IReadOnlyList<Setter> Setters() =>
        TestsOnASharedServer()
            .SelectMany(f => SetGlobal.Matches(f.Text).Concat(SetByTheGuard.Matches(f.Text)).Select(m => new Setter(f.File, m.Groups[1].Value, f.Text)))
            .DistinctBy(s => (s.File, s.Variable))
            .ToList();

    [Test]
    public void TheCensusFindsTheSetters() =>
        Assert.That(Setters().Select(s => s.Variable).Distinct().Count(), Is.GreaterThanOrEqualTo(6),
            "the census reads the fixtures that set a global; fewer means it is looking in the wrong place");

    [Test]
    public void EveryTestThatSetsAGlobal_TakesTheGuardForIt() =>
        Assert.That(Setters().Where(s => IsUnguarded(s.Variable, s.Text)).Select(s => $"{s.File}: {s.Variable}"), Is.Empty,
            "take ServerGlobalGuard.Exclusive when the value breaks other tests, ServerGlobalGuard.Variable when only another setter can");

    [Test]
    public void AFixtureThatMustBeAlone_CarriesTheCategoryTheRunnerReads() =>
        Assert.That(Setters().Where(s => LacksItsCategory(s.Text)).Select(s => s.File).Distinct(), Is.Empty,
            "without [Category(\"ServerGlobal\")] the runner starts it beside the processes it waits for");

    // Without it a process that lost its place goes on testing beside a setter, and its failures do not say why.
    [Test]
    public void EveryIntegrationTestProject_FailsItsTestsOnceItsPlaceIsLost()
    {
        var projects = RepoSources.CSharpFiles(includeTestProjects: true)
            .Select(path => (Path: path, Project: Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/').Split('/').FirstOrDefault(part => part.EndsWith(".IntegrationTests", StringComparison.Ordinal))))
            .Where(f => f.Project != null).GroupBy(f => f.Project).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(projects.Select(p => p.Key), Is.SupersetOf(new[] { "Schema.IntegrationTests", "SchemaQuench.IntegrationTests", "SchemaTongs.IntegrationTests", "DataTongs.IntegrationTests" }));
            Assert.That(projects.Where(p => !p.Any(f => Present.IsMatch(File.ReadAllText(f.Path)))).Select(p => p.Key), Is.Empty,
                "add [assembly: ServerPresence] to the project");
        });
    }

    [Test]
    public void NoTestChangesASqlServerOrPostgreSqlServerSetting()
    {
        var settings = TestsOnASharedServer().SelectMany(f => ServerSettingsIn(f.Text).Select(s => (f.File, Statement: s))).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(settings.Count(s => s.Statement == LeftOnForEveryTest), Is.GreaterThan(0), "the search reads the one setting that is allowed; none means it finds nothing");
            Assert.That(settings.Where(s => s.Statement != LeftOnForEveryTest).Select(s => $"{s.File}: {s.Statement}").Distinct(), Is.Empty,
                "the whole server sees it, other test processes included: put the test in ServerSettings, which has a server of its own, or give these engines a guard");
        });
    }

    [Test]
    public void ATestThatEnablesCdc_CarriesTheCategoryTheRunnerReads()
    {
        var tests = TestsOnASharedServer().ToList();
        var enable = tests.Where(f => CallsCdcEnable(f.Text)).ToList();
        var declare = tests.Where(f => DeclaresCdcOn(f.Text)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(enable.Select(f => f.File), Is.SupersetOf(EnableCdcWithoutTheCategory), "an exception that enables nothing any more: take it out of the list");
            Assert.That(declare.Select(f => f.File), Is.SupersetOf(DeclareCdcWhereItIsOff), "an exception that declares nothing any more: take it out of the list");
            Assert.That(enable.Where(f => !RunsAlone(f.Text)).Select(f => f.File).Except(EnableCdcWithoutTheCategory), Is.Empty,
                "enabling CDC can deadlock with another test process: move the test to a fixture with [Category(\"ServerGlobal\")]");
            Assert.That(declare.Where(f => !RunsAlone(f.Text)).Select(f => f.File).Except(DeclareCdcWhereItIsOff), Is.Empty,
                "deploying EnableCDC true enables CDC: move the test to a fixture with [Category(\"ServerGlobal\")]");
        });
    }

    // Tests of any fixture may deploy a package from these folders, so none of them can turn CDC on.
    [Test]
    public void NoTestPackageDeclaresCdc()
    {
        var folders = new[] { "TestProducts" }.Select(f => Path.Join(RepoSources.Root, f))
            .Concat(Directory.EnumerateDirectories(RepoSources.Root).SelectMany(d => Directory.EnumerateDirectories(d, "*.IntegrationTests")).Select(d => Path.Join(d, "Fixtures")))
            .Where(Directory.Exists);
        var packages = folders.SelectMany(f => Directory.EnumerateFiles(f, "*.json", SearchOption.AllDirectories)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(packages, Is.Not.Empty, "the search reads the test packages");
            Assert.That(packages.Where(f => DeclaresCdc.IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(RepoSources.Root, f)), Is.Empty,
                "write the package in a fixture with [Category(\"ServerGlobal\")] instead");
        });
    }

    // The runner compares these globals around each engine's processes: a killed setter leaves its value behind.
    [Test]
    public void TheRunnerReadsBackEveryGlobalATestSets()
    {
        var planner = File.ReadAllText(Path.Join(RepoSources.Root, "scripts", "suite_processes.py"));
        var listed = planner[planner.IndexOf("SERVER_GLOBALS = (", StringComparison.Ordinal)..];
        listed = listed[..listed.IndexOf(')', StringComparison.Ordinal)];
        Assert.That(Setters().Select(s => s.Variable).Distinct().Where(v => !listed.Contains($"\"{v}\"", StringComparison.Ordinal)), Is.Empty,
            "add it to SERVER_GLOBALS in scripts/suite_processes.py");
    }

    [TestCase("Exec(\"EXEC sp_configure 'max degree of parallelism', 1; RECONFIGURE;\");", "sp_configure 'max degree of parallelism', 1")]
    [TestCase("Exec($\"EXEC sp_configure '{name}', 1\");", "sp_configure '{name}', 1")]
    [TestCase("Exec(\"EXEC sp_configure 'contained database authentication', 0\");", "sp_configure 'contained database authentication', 0")]
    [TestCase("Exec(\"ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU = 0\");", "ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU = 0")]
    [TestCase("Exec(\"DBCC TRACEON(1222, -1)\");", "DBCC TRACEON(1222, -1)")]
    [TestCase("Exec(\"ALTER DATABASE [model] SET RECOVERY SIMPLE\");", "ALTER DATABASE [model] SET RECOVERY SIMPLE")]
    [TestCase("Exec(\"ALTER SYSTEM SET work_mem = '1MB'\");", "ALTER SYSTEM SET work_mem = '1MB'")]
    [TestCase("Exec(\"DBCC TRACEON(1222)\");", null)]
    [TestCase("Exec(\"ALTER DATABASE [model_copy] SET RECOVERY SIMPLE\");", null)]
    [TestCase("// sp_configure 'filestream access level'", null)]
    public void TheSearchForServerSettings_FindsEachForm(string line, string found) =>
        Assert.That(ServerSettingsIn(line), Is.EqualTo(found == null ? [] : new[] { found }));

    [TestCase("Exec(\"EXEC sys.sp_cdc_enable_db\");", true, false)]
    [TestCase("Exec(\"EXEC [sys].[sp_cdc_enable_table] @source_schema = N'dbo'\");", true, false)]
    [TestCase("setupDatabase: CdcTestDatabase.EnableWithJobs,", true, false)]
    [TestCase("  \"EnableCDC\": true,", false, true)]
    [TestCase("  \"\"EnableCDC\"\": true,", false, true)]
    [TestCase("var json = \"{\\\"EnableCDC\\\": true}\";", false, true)]
    [TestCase("deploy(CdcTable(enableCdc: true, extraColumn: false));", false, true)]
    [TestCase("<EnableCDC>true</EnableCDC>", false, true)]
    [TestCase("  \"EnableCDC\": false,", false, false)]
    [TestCase("EXEC sys.sp_cdc_disable_table @source_schema = N'dbo'", false, false)]
    [TestCase("// EXEC sys.sp_cdc_enable_db", false, false)]
    public void TheSearchForCdc_FindsEachForm(string line, bool enables, bool declares) =>
        Assert.That((CallsCdcEnable(line), DeclaresCdcOn(line)), Is.EqualTo((enables, declares)));

    [TestCase("Exec(\"SET GLOBAL some_global = 1\");")]
    [TestCase("Exec(\"USE x; SET GLOBAL some_global = 1\");")]
    [TestCase("    SET @@GLOBAL.some_global = 1;")]
    public void TheCensus_FindsASetterAnywhereInAStatement(string line) =>
        Assert.That(SetGlobal.Matches(line).Select(m => m.Groups[1].Value), Is.EqualTo(new[] { "some_global" }));

    [Test]
    public void TheChecks_CatchAMissingGuardAndAMissingCategory()
    {
        const string guarded = "ServerGlobalGuard.Exclusive(Platform.MySQL, cs, \"some_global\");";
        Assert.Multiple(() =>
        {
            Assert.That(IsUnguarded("some_global", "Exec(\"SET GLOBAL some_global = 1\");"), Is.True);
            Assert.That(IsUnguarded("other_global", guarded), Is.True, "a guard for one variable covers no other");
            Assert.That(IsUnguarded("some_global", guarded), Is.False);
            Assert.That(LacksItsCategory(guarded), Is.True);
            Assert.That(LacksItsCategory("[Category(\"ServerGlobal\")]" + guarded), Is.False);
        });
    }
}
