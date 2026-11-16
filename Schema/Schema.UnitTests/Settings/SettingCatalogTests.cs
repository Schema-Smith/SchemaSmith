// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Settings;

namespace Schema.UnitTests.Settings;

public class SettingCatalogTests
{
    [TestCase(Platform.PostgreSQL, new[] { "12", "13", "14", "15", "16", "17", "18" })]
    [TestCase(Platform.MySQL, new[] { "5.7", "8.0", "8.4", "9.7", "26" })]
    [TestCase(Platform.MariaDb, new[] { "10.2", "10.3", "10.4", "10.5", "10.6", "11.4", "11.8", "12.3", "13.0" })]
    [TestCase(Platform.SqlServer, new[] { "10", "11", "12", "13", "14", "15", "16", "17" })]
    public void EachEngine_IsCapturedFromEverySupportedVersion(Platform platform, string[] versions)
    {
        Assert.That(SettingCatalog.Versions(platform), Is.EqualTo(versions));
        foreach (var version in versions)
            Assert.That(SettingCatalog.CapturedFrom(platform, version), Does.StartWith(version.Split('.')[0]), $"{platform} {version} names the server it came from");
    }

    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "max_connections")]
    [TestCase(Platform.PostgreSQL, SettingScope.Database, "Parameter", "work_mem")]
    [TestCase(Platform.MySQL, SettingScope.Server, "Variable", "max_connections")]
    [TestCase(Platform.MariaDb, SettingScope.Server, "Variable", "max_connections")]
    [TestCase(Platform.MySQL, SettingScope.Database, "Option", "CHARACTER SET")]
    [TestCase(Platform.SqlServer, SettingScope.Server, "Configuration", "max degree of parallelism")]
    [TestCase(Platform.SqlServer, SettingScope.Database, "Option", "RECOVERY")]
    public void ASettingEveryVersionHas_IsListedOnEach(Platform platform, SettingScope scope, string kind, string name)
    {
        var entry = SettingCatalog.Find(platform, scope, kind, name);
        Assert.That(entry, Is.Not.Null, $"{name} is in the {platform} catalog");
        Assert.That(entry!.Versions, Is.EquivalentTo(SettingCatalog.Versions(platform)));
    }

    [Test]
    public void APostgreSqlSetting_SaysWhatItTakes_AndWhetherItNeedsARestart()
    {
        var maxConnections = SettingCatalog.Find(Platform.PostgreSQL, SettingScope.Server, "Parameter", "max_connections")!.On("18")!;
        var logStatement = SettingCatalog.Find(Platform.PostgreSQL, SettingScope.Server, "Parameter", "log_statement")!.On("18")!;
        Assert.Multiple(() =>
        {
            Assert.That((maxConnections.Type, maxConnections.Min, maxConnections.Restart), Is.EqualTo(("integer", "1", (bool?)true)));
            Assert.That(logStatement.Values, Is.EquivalentTo(new[] { "none", "ddl", "mod", "all" }));
            Assert.That(logStatement.Restart, Is.False);
        });
    }

    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "max_connections", "0", "below the minimum 1")]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "max_connections", "200", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Database, "Parameter", "work_mem", "64MB", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Database, "Parameter", "work_mem", "1kB", "below the minimum 64 (kB)")]
    [TestCase(Platform.PostgreSQL, SettingScope.Database, "Parameter", "statement_timeout", "30s", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "log_statement", "ALL", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "log_statement", "verbose", "'verbose' is not one of none, ddl, mod, all")]
    [TestCase(Platform.MySQL, SettingScope.Server, "Variable", "max_connections", "0", "below the minimum 1")]
    [TestCase(Platform.MySQL, SettingScope.Server, "Variable", "max_connections", "500", null)]
    [TestCase(Platform.MariaDb, SettingScope.Server, "Variable", "sql_mode", "ANSI_QUOTES,STRICT_TRANS_TABLES", null)]
    [TestCase(Platform.MariaDb, SettingScope.Server, "Variable", "sql_mode", "STRICT_TRANS_TABLES,NO_SUCH_MODE", "'NO_SUCH_MODE' is not one of")]
    [TestCase(Platform.SqlServer, SettingScope.Server, "Configuration", "max degree of parallelism", "-1", "below the minimum 0")]
    [TestCase(Platform.SqlServer, SettingScope.Database, "Option", "RECOVERY", "PARTIAL", "'PARTIAL' is not one of FULL, BULK_LOGGED, SIMPLE")]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "no_such_parameter", "1", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "synchronous_commit", "true", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "synchronous_commit", "no", null)]
    [TestCase(Platform.PostgreSQL, SettingScope.Server, "Parameter", "synchronous_commit", "maybe", "'maybe' is not one of")]
    [TestCase(Platform.MariaDb, SettingScope.Server, "Variable", "autocommit", "TRUE", null)]
    [TestCase(Platform.MariaDb, SettingScope.Server, "Variable", "autocommit", "0", null)]
    public void Check_RefusesOnlyAValueNoVersionTakes(Platform platform, SettingScope scope, string kind, string name, string value, string refusal)
    {
        var reason = SettingCatalog.Check(platform, scope, kind, name, value);
        if (refusal == null) Assert.That(reason, Is.Null);
        else Assert.That(reason, Does.Contain(refusal));
    }

    [Test]
    public void AMisspelledName_GetsTheNearestNames() =>
        Assert.That(SettingCatalog.Suggest(Platform.PostgreSQL, SettingScope.Server, "Parameter", "max_conections"), Does.Contain("max_connections"));

    [TestCase(Platform.PostgreSQL, 17, "17")]
    [TestCase(Platform.MySQL, 804, "8.4")]
    [TestCase(Platform.MySQL, 2600, "26")]
    [TestCase(Platform.MariaDb, 1104, "11.4")]
    [TestCase(Platform.SqlServer, 16, "16")]
    [TestCase(Platform.PostgreSQL, 11, null)]
    public void AServerVersion_FindsItsCatalog(Platform platform, int comparable, string key) =>
        Assert.That(SettingCatalog.VersionKey(platform, comparable), Is.EqualTo(key));

    // A script a package runs on every deploy must not carry a value the server refuses every time.
    [Test]
    public void RenderScript_RefusesAnOutOfRangePostgreSqlOrMySqlValue()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => new PostgreSqlServerParameterDescriptor().RenderScript("max_connections", "0", null),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("below the minimum"));
            Assert.That(() => new PostgreSqlDatabaseParameterDescriptor().RenderScript("work_mem", "1kB", "db"),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("below the minimum"));
            Assert.That(() => new MySqlVariableDescriptor(Platform.MySQL, 8).RenderScript("max_connections", "0", null),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("below the minimum"));
            Assert.That(new PostgreSqlServerParameterDescriptor().RenderScript("max_connections", "200", null), Does.Contain("ALTER SYSTEM"));
        });
    }
}
