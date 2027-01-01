// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// MariaDB keeps a column's own check in the column's definition, so a change of the column that leaves it out removes it.
/// The environment's drop setting and PreventDrop keep one the package does not declare, as they keep a table's check.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
[TestFixture]
public class KeptColumnCheckDeployTests : ObjectScriptDeployFixture
{
    private const string Table = "kcc_orders";

    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "KeptColumnCheckProduct";

    [SetUp]
    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS `{Table}`");

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void WithDropsOff_ATypeChange_KeepsTheColumnsOwnCheck(bool preventDrop, bool whatIf)
    {
        if (ServerVersionPatch() < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        MakeIt("BIGINT");

        var run = Deploy(whatIf: whatIf, preventDrop: preventDrop, keepChecks: !preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(Scalar($"SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'qty'"), Is.EqualTo(whatIf ? "int" : "bigint"));
            Assert.That(Scalar($"SELECT SchemaSmith_ColumnLevelCheck(DATABASE(), '{Table}', 'qty')"), Is.EqualTo("`qty` >= 0"));
            Assert.That(run.Audit.Where(r => r.ObjectType == "constraint").Select(r => $"{r.ObjectName} {r.Action}"),
                Is.EqualTo(preventDrop ? new[] { $"{Table}.qty dropSuppressed" } : []), run.DescribeAudit());
        });
    }

    // The setting is read as the tool reads it, from the environment and the package.
    [TestCase("true", 5)]
    [TestCase("false", 0)]
    public void ADriftCheck_CountsTheColumnsOwnCheck_OnlyWhereTheDeployDropsIt(string setting, int exitCode)
    {
        if (ServerVersionPatch() < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        MakeIt("INT");
        Deploy(keepChecks: true);

        var run = RunDrift(settings: new Dictionary<string, string> { ["KindleTheForge"] = "false", ["DropCheckConstraintsRemovedFromProduct"] = setting });

        Assert.That(run.ExitCode, Is.EqualTo(exitCode), run.Describe());
    }

    private void MakeIt(string declaredType)
    {
        Exec($"CREATE TABLE `{Table}` (`id` INT NOT NULL PRIMARY KEY, `qty` INT NULL CHECK (`qty` >= 0)) ENGINE=InnoDB");
        WritePackage("");
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}", "Engine": "InnoDB",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "qty", "DataType": "{{declaredType}}", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
    }

    private int ServerVersionPatch() => System.Convert.ToInt32(Scalar("SELECT SchemaSmith_ServerVersionPatchNum()"));
}
