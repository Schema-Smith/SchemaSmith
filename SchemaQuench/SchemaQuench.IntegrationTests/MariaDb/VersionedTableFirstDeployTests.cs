// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// A whole deploy of a system-versioned table with a primary key and explicit period columns, then a second deploy. MariaDB
/// adds the row-end column to the primary key itself; that must not read as a key the package changed, here or later, and
/// with system_versioning_alter_history at its default (ERROR) no deploy may need to alter the key.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class VersionedTableFirstDeployTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "VersionedFirstDeployProduct";

    private const string Table = "vfd_prices";

    private void Package(bool explicitPeriodColumns)
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");
        WritePackage("");
        var period = explicitPeriodColumns ? """
                , {"Name":"`row_from`","DataType":"TIMESTAMP(6)","Nullable":false,"GeneratedAlways":"RowStart"},
                {"Name":"`row_to`","DataType":"TIMESTAMP(6)","Nullable":false,"GeneratedAlways":"RowEnd"}
            """ : "";
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "`{{Table}}`", "IsSystemVersioned": true, "Columns": [
                {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`price`","DataType":"INT","Nullable":true} {{period}} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"},
                           {"Name":"`uq_price`","Unique":true,"IndexColumns":"`price`"} ] }
            """);
    }

    // MariaDB gained system versioning in 10.3; on the 10.2 floor the table cannot be created, so the state under test
    // cannot exist there.
    [SetUp]
    public void RequireSystemVersioning()
    {
        var serverVersion = Scalar("SELECT VERSION()")?.ToString() ?? "";
        if (!FixtureSetup.SupportsSystemVersioning(serverVersion))
            Assert.Ignore($"MariaDB {serverVersion} predates system-versioned tables (10.3), so this state cannot be created on the supported floor.");
    }

    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");

    [TestCase(true, TestName = "Explicit period columns")]
    [TestCase(false, TestName = "Implicit period columns")]
    public void TheFirstDeployCreatesIt_AndTheSecondChangesNothing_WithAlterHistoryAtItsDefault(bool explicitPeriodColumns)
    {
        Package(explicitPeriodColumns);
        Assert.That(Scalar("SELECT @@system_versioning_alter_history")?.ToString(), Is.EqualTo("ERROR"), "setup: the server default");

        var first = Deploy(expectSuccess: false);
        var second = Deploy(expectSuccess: false);

        static string Fails(DeployResult r) => r.Failure?.Error ?? string.Join(" | ", r.Log.Where(l => l != null && l.Contains("ERROR", StringComparison.Ordinal)));
        Assert.Multiple(() =>
        {
            Assert.That(first.Failure?.Error, Is.Null, "the first deploy failed: " + Fails(first));
            Assert.That(first.Log.Where(l => l != null && (l.Contains("primary key", StringComparison.OrdinalIgnoreCase) || (l.Contains("uq_price", StringComparison.Ordinal) && !l.Contains("Create index", StringComparison.Ordinal)))), Is.Empty,
                "the first deploy touched a key it had just created");
            Assert.That(second.Failure?.Error, Is.Null, "the second deploy failed: " + Fails(second));
            Assert.That(second.Log.Where(l => l != null && (l.Contains("primary key", StringComparison.OrdinalIgnoreCase) || l.Contains("uq_price", StringComparison.Ordinal))), Is.Empty,
                "the second deploy touched a key");
            Assert.That(Scalar($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND TABLE_TYPE = 'SYSTEM VERSIONED'")?.ToString(),
                Is.EqualTo("1"), "the table is system-versioned");
        });
    }

    private void KeyedPackage(bool explicitPeriodColumns, string key)
    {
        var period = explicitPeriodColumns ? """
                , {"Name":"`row_from`","DataType":"TIMESTAMP(6)","Nullable":false,"GeneratedAlways":"RowStart"},
                {"Name":"`row_to`","DataType":"TIMESTAMP(6)","Nullable":false,"GeneratedAlways":"RowEnd"}
            """ : "";
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "`{{Table}}`", "IsSystemVersioned": true, "Columns": [
                {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`k`","DataType":"INT","Nullable":false} {{period}} ],
              "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`{{key}}`"} ] }
            """);
    }

    private string LeadingKeyColumn() => Scalar(
        $"SELECT COLUMN_NAME FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND INDEX_NAME = 'PRIMARY' AND SEQ_IN_INDEX = 1")?.ToString();

    // A real change to an existing versioned table's primary key rewrites its history: refused with the setting named
    // under the server default, applied with SystemVersioningAlterHistory=KEEP. (2.8.0 never compared these keys.)
    [TestCase(true, false, TestName = "Explicit period columns, key change refused by default")]
    [TestCase(true, true, TestName = "Explicit period columns, key change applied with KEEP")]
    [TestCase(false, false, TestName = "Implicit period columns, key change refused by default")]
    [TestCase(false, true, TestName = "Implicit period columns, key change applied with KEEP")]
    public void ADeclaredPrimaryKeyChange_IsRefusedNamingTheSetting_OrAppliedWithKeep(bool explicitPeriodColumns, bool keep)
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`");
        WritePackage("");
        KeyedPackage(explicitPeriodColumns, "id");
        Deploy();
        KeyedPackage(explicitPeriodColumns, "k");

        var result = Deploy(expectSuccess: false, settings: keep ? new System.Collections.Generic.Dictionary<string, string> { ["SystemVersioningAlterHistory"] = "KEEP" } : null);

        Assert.Multiple(() =>
        {
            if (keep)
            {
                Assert.That(result.Failure?.Error, Is.Null, "with KEEP the key change failed");
                Assert.That(LeadingKeyColumn(), Is.EqualTo("k"), "with KEEP the key was not replaced");
            }
            else
            {
                Assert.That(result.Failure?.Error ?? "(the deploy did not stop)", Does.Contain(Table).And.Contain("SystemVersioningAlterHistory=KEEP"));
                Assert.That(LeadingKeyColumn(), Is.EqualTo("id"), "the key changed without KEEP");
            }
        });
    }
}
