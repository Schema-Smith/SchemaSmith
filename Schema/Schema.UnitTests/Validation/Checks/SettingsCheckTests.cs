// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Validation;
using Schema.Validation.Checks;

namespace Schema.UnitTests.Validation.Checks;

[TestFixture]
public class SettingsCheckTests
{
    private static Setting S(string kind, string name, bool? fix = true, DriftLevel? onDrift = DriftLevel.Warn, string gate = null, string variant = null, string value = "1") =>
        new() { Kind = kind, Name = name, Value = value, Fix = fix, OnDrift = onDrift, ShouldApplyExpression = gate, VariantName = variant };

    private static SettingsFile File(SettingScope scope, params Setting[] settings) =>
        new() { Scope = scope, FilePath = scope == SettingScope.Server ? "pkg/ServerSettings.json" : "pkg/Templates/Main/DatabaseSettings.json", Settings = settings.ToList() };

    private static ValidationContext Context(Platform platform, SettingsFile server = null, SettingsFile database = null, bool schemaTemplate = false)
    {
        var template = new Template { Name = "Main", DatabaseSettings = database, SchemaIdentificationScript = schemaTemplate ? "SELECT 'dbo'" : null };
        return new ValidationContext(new Product { Name = "Acme", Platform = platform, ServerSettings = server }, [template], "pkg");
    }

    private static Finding[] Run(ValidationContext ctx) => new SettingsCheck().Run(ctx).ToArray();

    [Test]
    public void NoSettingsFiles_NoFindings()
    {
        Assert.That(Run(Context(Platform.SqlServer)), Is.Empty);
    }

    [Test]
    public void ValidDeclarations_NoFindings()
    {
        var ctx = Context(Platform.SqlServer,
            server: File(SettingScope.Server, S("Configuration", "max degree of parallelism", gate: "SELECT 1", variant: "OLTP"),
                S("Configuration", "max degree of parallelism", gate: "SELECT 0", variant: "DW"), S("TraceFlag", "1117")),
            database: File(SettingScope.Database, S("Option", "RECOVERY", value: "SIMPLE"), S("ScopedConfiguration", "MAXDOP")));

        Assert.That(Run(ctx), Is.Empty);
    }

    [Test]
    public void UnknownKind_IsSS_SET_001_NamingTheKindsThePlatformHas()
    {
        var findings = Run(Context(Platform.PostgreSQL, server: File(SettingScope.Server, S("Variable", "work_mem"))));

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Code, Is.EqualTo("SS-SET-001"));
            Assert.That(findings[0].Severity, Is.EqualTo(Severity.Error));
            Assert.That(findings[0].Location, Is.EqualTo("ServerSettings.json / Variable 'work_mem'"));
            Assert.That(findings[0].Message, Does.Contain("'Variable'").And.Contain("Parameter"));
        });
    }

    [TestCase(null, DriftLevel.Warn)]
    [TestCase(true, null)]
    public void MissingFixOrOnDrift_IsSS_SET_002(bool? fix, DriftLevel? onDrift)
    {
        var findings = Run(Context(Platform.MySQL, server: File(SettingScope.Server, S("Variable", "max_connections", fix, onDrift))));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-002" }));
        Assert.That(findings[0].Message, Does.Contain("must state Fix and OnDrift"));
    }

    [Test]
    public void TwoDeclarationsOfOneSetting_EitherUngated_IsSS_SET_003()
    {
        var findings = Run(Context(Platform.SqlServer, database: File(SettingScope.Database,
            S("Option", "RECOVERY", value: "SIMPLE"), S("option", "recovery", gate: "SELECT 1", variant: "Prod", value: "FULL"))));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-003" }));
        Assert.That(findings[0].Location, Is.EqualTo("Template 'Main' / DatabaseSettings.json / Option 'RECOVERY'"));
    }

    [Test]
    public void DatabaseSettingsOnASchemaTemplate_IsSS_SET_004()
    {
        var findings = Run(Context(Platform.PostgreSQL, database: File(SettingScope.Database, S("Parameter", "work_mem", value: "4MB")), schemaTemplate: true));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-004" }));
        Assert.That(findings[0].Message, Does.Contain("runs once per database"));
    }

    [Test]
    public void SettingWithoutAValue_IsSS_SET_002()
    {
        var s = S("Variable", "sql_mode");
        s.Value = null;
        var findings = Run(Context(Platform.MySQL, server: File(SettingScope.Server, s)));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-002" }));
        Assert.That(findings[0].Message, Does.Contain("must state a Value"));
    }

    [Test]
    public void SettingWithoutAName_IsSS_SET_002_Too_AndNamesTheFile()
    {
        var findings = Run(Context(Platform.SqlServer, server: File(SettingScope.Server, S("Configuration", null))));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-002" }));
        Assert.That(findings[0].Message, Does.Contain("has no Name"));
    }

    // Only the server refused an out-of-range value, during the deploy, though the catalog knows the range offline.
    [Test]
    public void AServerValueNoVersionTakes_IsSS_SET_005_AWarningSayingWhy()
    {
        var findings = Run(Context(Platform.PostgreSQL, server: File(SettingScope.Server, S("Parameter", "work_mem", value: "32kB"))));

        Assert.That(findings, Has.Exactly(1).Items);
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Code, Is.EqualTo("SS-SET-005"));
            Assert.That(findings[0].Severity, Is.EqualTo(Severity.Warning));
            Assert.That(findings[0].Location, Is.EqualTo("ServerSettings.json / Parameter 'work_mem'"));
            Assert.That(findings[0].Message, Does.Contain("work_mem = 32kB: below the minimum 64 (kB)"));
        });
    }

    // MySQL took max_connections = 0 as 1 and the deploy could no longer connect; a deploy now leaves such a value unsent on
    // every engine, which is what the warning says, whether the engine would refuse it or hold the nearest number instead.
    [TestCase(Platform.SqlServer, "Configuration", "cost threshold for parallelism", "40000", "above the maximum 32767,")]
    [TestCase(Platform.PostgreSQL, "Parameter", "work_mem", "32kB", "below the minimum 64 (kB),")]
    [TestCase(Platform.MySQL, "Variable", "max_connections", "0", "below the minimum 1,")]
    [TestCase(Platform.MariaDb, "Variable", "max_connections", "0", "below the minimum 10,")]
    [TestCase(Platform.MariaDb, "Variable", "transaction_isolation", "SNAPSHOT", "'SNAPSHOT' is not one of")]
    public void AnOutOfRangeValue_SaysADeployLeavesTheServersValue(Platform platform, string kind, string name, string value, string why)
    {
        var findings = Run(Context(platform, server: File(SettingScope.Server, S(kind, name, value: value))));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-005" }));
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Message, Does.Contain($"{name} = {value}: {why}"));
            Assert.That(findings[0].Message, Does.EndWith("A deploy does not send it: it reports that the setting cannot be fixed, and the server keeps its value."));
        });
    }

    [Test]
    public void ADatabaseValueNotAmongTheWords_IsSS_SET_005_ForTheTemplate()
    {
        var findings = Run(Context(Platform.PostgreSQL, database: File(SettingScope.Database, S("Parameter", "log_statement", value: "everything"))));

        Assert.That(findings.Select(f => f.Code), Is.EqualTo(new[] { "SS-SET-005" }));
        Assert.Multiple(() =>
        {
            Assert.That(findings[0].Location, Is.EqualTo("Template 'Main' / DatabaseSettings.json / Parameter 'log_statement'"));
            Assert.That(findings[0].Message, Does.Contain("'everything' is not one of none, ddl, mod, all"));
        });
    }

    [TestCase("work_mem", "64kB")]
    [TestCase("work_mem", "4MB")]
    [TestCase("log_statement", "ddl")]
    [TestCase("no_such_parameter", "32kB")]
    public void AValueTheCatalogTakesOrCannotJudge_HasNoFinding(string name, string value)
    {
        Assert.That(Run(Context(Platform.PostgreSQL, server: File(SettingScope.Server, S("Parameter", name, value: value)))), Is.Empty);
    }

    // MariaDB 11.4+ reports a shared collation by its full name; the catalog once listed only the short one.
    [Test]
    public void AMariaDbFullCollationName_HasNoFinding()
    {
        Assert.That(Run(Context(Platform.MariaDb, database: File(SettingScope.Database, S("Option", "COLLATE", value: "utf8mb4_uca1400_ai_ci")))), Is.Empty);
    }

    [Test]
    public void IsRegistered()
    {
        Assert.That(ValidationCheckRegistry.Default().OfType<SettingsCheck>(), Has.Exactly(1).Items);
    }
}
