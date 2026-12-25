// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A changed computed column is dropped in one step and added back in a later one, with the package's own scripts in
/// between (#928). A deploy that stops there puts the column back as it was.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class ComputedColumnPutBackTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ComputedPutBackProduct";

    private const string Table = "cpb_t", Function = "cpb_twice";
    private string _checkpointDir = "";

    [SetUp]
    public void OwnCheckpoints()
    {
        _checkpointDir = Path.Join(Path.GetTempPath(), $"Checkpoint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_checkpointDir);
    }

    [TearDown]
    public void DropThem()
    {
        DropObjects();
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    private void DropObjects()
    {
        Exec($"IF OBJECT_ID('dbo.{Table}') IS NOT NULL DROP TABLE dbo.{Table}");
        Exec($"IF OBJECT_ID('dbo.{Function}') IS NOT NULL DROP FUNCTION dbo.{Function}");
    }

    private static string Json(string expression, string extra = "", string index = "") => $$"""
        { "Schema": "[dbo]", "Name": "[{{Table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[v]", "DataType": "INT", "Nullable": true, "ComputedExpression": "{{expression}}"{{extra}} } ],
          "Indexes": [ { "Name": "[PK_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" }{{index}} ] }
        """;

    private void Declare(string expression, string extra = "", string index = "") => WriteFile("Tables", $"dbo.{Table}.json", Json(expression, extra, index));

    private void DeployedWithARow(string extra = "", string index = "")
    {
        DropObjects();
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Between", "step.sql", "SELECT 1;");
        Declare("[id]*(2)", extra, index);
        Deploy();
        Exec($"INSERT dbo.{Table} (id) VALUES (7)");
    }

    // Without the column the read itself would fail, which says nothing about why.
    private string V() => Count($"SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.{Table}') AND [name] = 'v'") == 0
        ? "no column v"
        : Scalar($"SELECT CONVERT(VARCHAR(20), v) FROM dbo.{Table}")?.ToString();

    [TestCase(false)]
    [TestCase(true)]
    public void ARefusedExpression_LeavesTheColumnAsItWas_AndTheCorrectedOneDeploys(bool legacyEncoding)
    {
        if (legacyEncoding) UseTheLegacyEncodingDatabase();
        DeployedWithARow();

        Declare("[no_such]*(3)");
        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error, Does.Contain("no_such"), "the server's own error is the failure: " + string.Join("\n", refused.Log));
            Assert.That(V(), Is.EqualTo("14"), "the old column is back");
            Assert.That(refused.Audit.Where(r => r.Action == "dropped" && r.ObjectName.Contains("[v]")), Is.Empty, "the summary does not say it was dropped");
            Assert.That(refused.Log, Has.Some.Contains("Putting back"), "the log says it was put back");
        });

        Declare("[id]*(3)");
        Deploy();
        Assert.That(V(), Is.EqualTo("21"), "the corrected expression deploys");
    }

    [Test]
    public void AFailingScriptBeforeTheAdd_LeavesTheColumnAsItWas_AndTheResumedDeployChangesIt()
    {
        DeployedWithARow();

        Declare("[id]*(3)");
        WriteFile("Between", "step.sql", "SELECT * FROM cpb_no_such_table;");
        var stopped = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.Multiple(() =>
        {
            Assert.That(stopped.Failure, Is.Not.Null, "setup: the script stops the deploy: " + string.Join("\n", stopped.Log));
            Assert.That(V(), Is.EqualTo("14"), "the old column is back");
        });

        WriteFile("Between", "step.sql", "SELECT 1;");
        Deploy(checkpointDir: _checkpointDir, resume: true);
        Assert.That(V(), Is.EqualTo("21"), "the resumed deploy does not take the column that was put back for the declared one");
    }

    // Why the expression is not tried before the drop: the function it calls arrives in between.
    [Test]
    public void AnExpressionCallingAFunctionThePackageCreatesInBetween_Deploys()
    {
        DeployedWithARow();

        WriteFile("Between", "step.sql", $"CREATE FUNCTION dbo.{Function}(@n INT) RETURNS INT AS BEGIN RETURN @n * 5 END");
        Declare($"[dbo].[{Function}]([id])");
        Deploy();

        Assert.That(V(), Is.EqualTo("35"));
    }

    [Test]
    public void APersistedNotNullColumnWithAnIndex_ComesBackPersisted_AndTheNextDeployBuildsTheIndex()
    {
        const string extra = ", \"Persisted\": true", index = ", { \"Name\": \"[IX_cpb_v]\", \"IndexColumns\": \"[v]\" }";
        const string shape = $"SELECT CONVERT(VARCHAR(1), is_persisted) + '|' + CONVERT(VARCHAR(1), is_nullable) FROM sys.computed_columns WHERE [object_id] = OBJECT_ID('dbo.{Table}')";
        static string NotNull(string json) => json.Replace("\"Nullable\": true", "\"Nullable\": false");
        DropObjects();
        WritePackage("");
        WriteFile("Tables", $"dbo.{Table}.json", NotNull(Json("[id]*(2)", extra, index)));
        Deploy();
        Exec($"INSERT dbo.{Table} (id) VALUES (7)");
        Assert.That(Scalar(shape)?.ToString(), Is.EqualTo("1|0"), "setup: persisted and NOT NULL");

        WriteFile("Tables", $"dbo.{Table}.json", NotNull(Json("[no_such]*(3)", extra, index)));
        Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(V(), Is.EqualTo("14"), "the old column is back");
            Assert.That(Scalar(shape)?.ToString(), Is.EqualTo("1|0"), "as it was");
        });

        WriteFile("Tables", $"dbo.{Table}.json", NotNull(Json("[id]*(3)", extra, index)));
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(V(), Is.EqualTo("21"));
            Assert.That(Count($"SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{Table}') AND [name] = 'IX_cpb_v'"), Is.EqualTo(1), "the index is built again");
        });
    }

    // The procedure is documented for direct use, with no SchemaQuench around it to act on the failure.
    [Test]
    public void ARefusedExpressionInADirectTableQuenchCall_LeavesTheColumnAsItWas()
    {
        DeployedWithARow();

        var error = Assert.Throws<SqlException>(() =>
            Exec($"EXEC SchemaSmith.TableQuench @ProductName = '{ProductName}', @DropTablesRemovedFromProduct = 0, @TableDefinitions = N'[{Json("[no_such]*(3)")}]'"));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("no_such"));
            Assert.That(V(), Is.EqualTo("14"), "the old column is back");
        });
    }
}
