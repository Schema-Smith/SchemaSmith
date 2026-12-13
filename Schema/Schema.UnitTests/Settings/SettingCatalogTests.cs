// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Domain.Settings;
using Schema.Settings;

namespace Schema.UnitTests.Settings;

public class SettingCatalogTests
{
    [TestCase(Platform.PostgreSQL, new[] { "12", "13", "14", "15", "16", "17", "18", "19" })]
    [TestCase(Platform.MySQL, new[] { "5.7", "8.0", "8.4", "9.7", "26" })]
    [TestCase(Platform.MariaDb, new[] { "10.2", "10.3", "10.4", "10.5", "10.6", "11.4", "11.8", "12.3", "13.0", "13.1" })]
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

    // MySQL 5.7 publishes no ranges: it is held to the range every later version agrees on, and not checked where they differ
    // (slave_parallel_workers takes 0 on 5.7, 8.0 and 8.4, and not from 9.7).
    [TestCase("max_connections", "0", "max_connections = 0: below the minimum 1")]
    [TestCase("max_connections", "500", null)]
    [TestCase("slave_parallel_workers", "0", null)]
    [TestCase("slave_parallel_workers", "5000", null)]
    public void OnMySql57_AValueIsCheckedAgainstTheRangeLaterVersionsAgreeOn(string name, string value, string refusal)
    {
        var reason = SettingCatalog.Check(Platform.MySQL, SettingScope.Server, "Variable", name, value, "5.7");
        Assert.That(reason, Is.EqualTo(refusal));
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

    // Every kind the catalog has a range or words for refuses as --Validate warns (SS-SET-005); SQL Server's and the MySQL
    // family's database options did not.
    [Test]
    public void RenderScript_RefusesAnOutOfRangeSqlServerOrDatabaseOptionValue()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => new SqlServerConfigurationDescriptor().RenderScript("cost threshold for parallelism", "40000", null),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("above the maximum 32767"));
            Assert.That(() => new SqlServerOptionDescriptor().RenderScript("RECOVERY", "PARTIAL", "db"),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("'PARTIAL' is not one of"));
            Assert.That(() => new MySqlOptionDescriptor().RenderScript("CHARACTER SET", "klingon", "db"),
                Throws.TypeOf<SettingValueException>().With.Message.Contains("'klingon' is not one of"));
            Assert.That(new SqlServerConfigurationDescriptor().RenderScript("cost threshold for parallelism", "50", null), Does.Contain("sp_configure"));
            Assert.That(new SqlServerOptionDescriptor().RenderScript("RECOVERY", "SIMPLE", "db"), Does.Contain("SET RECOVERY SIMPLE"));
            Assert.That(new MySqlOptionDescriptor().RenderScript("CHARACTER SET", "utf8mb4", "db"), Does.Contain("utf8mb4"));
        });
    }

    // --Validate warns (SS-SET-005) on exactly what Check refuses; a kind whose rendering skipped the catalog wrote a script
    // that --Validate would have warned about. Every catalogued setting, with a word or number outside what it takes.
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void RenderScript_RefusesEveryValueCheckRefuses(Platform platform)
    {
        var tried = 0;
        foreach (var scope in new[] { SettingScope.Server, SettingScope.Database })
        foreach (var kind in SettingKinds.For(platform, scope))
        foreach (var entry in SettingCatalog.Settings(platform, scope, kind))
        {
            var value = OutsideEveryDomain(entry);
            if (value == null || SettingCatalog.Check(platform, scope, kind, entry.Name, value) is not { } reason) continue;
            tried++;
            var descriptor = SettingDescriptors.For(platform, scope, kind, 0);
            // Refused for the catalog's reason or an earlier one of the descriptor's own (a SQL Server option's -1 is no keyword).
            Assert.That(() => descriptor.RenderScript(entry.Name, value, "db"), Throws.InstanceOf<SettingValueException>(),
                $"{platform} {scope} {kind} '{entry.Name}' = {value}: {reason}");
        }
        Assert.That(tried, Is.GreaterThan(0), $"no {platform} setting was tried");
    }

    private static string OutsideEveryDomain(SettingCatalogEntry entry)
    {
        if (entry.Domains.All(d => d.Values is { Count: > 0 })) return "no_such_word";
        var mins = entry.Domains.Select(d => decimal.TryParse(d.Min, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : (decimal?)null).ToList();
        return mins.All(m => m is > int.MinValue) ? (mins.Min()!.Value - 1).ToString(CultureInfo.InvariantCulture) : null;
    }

    // A MariaDB collation MySQL does not have is checked against MariaDB's catalog, not MySQL's.
    [Test]
    public void RenderScript_ChecksAMariaDbOptionAgainstMariaDb()
    {
        var mariaDb = SettingDescriptors.For(Platform.MariaDb, SettingScope.Database, "Option", 11);

        Assert.That(mariaDb.RenderScript("COLLATE", "utf8mb4_uca1400_ai_ci", "db"), Does.Contain("utf8mb4_uca1400_ai_ci"));
    }
}
