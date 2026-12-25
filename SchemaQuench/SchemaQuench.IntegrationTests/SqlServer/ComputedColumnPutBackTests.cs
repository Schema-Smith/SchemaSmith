// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A changed computed column is dropped in one step and added back in a later one, with the package's own scripts in
/// between (#928). A deploy that stops there puts the column back as it was. An ordinary column made computed keeps its
/// values until the add succeeds (#929): they cannot be put back.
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

    private const string Table = "cpb_t", Function = "cpb_twice", View = "cpb_v";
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
        Exec($"IF OBJECT_ID('dbo.{View}') IS NOT NULL DROP VIEW dbo.{View}");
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

    private void DeclareOrdinary() => WriteFile("Tables", $"dbo.{Table}.json", $$"""
        { "Schema": "[dbo]", "Name": "[{{Table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                       { "Name": "[v]", "DataType": "INT", "Nullable": false, "Default": "42" } ],
          "Indexes": [ { "Name": "[PK_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                       { "Name": "[IX_cpb_v]", "IndexColumns": "[v]" } ] }
        """);

    private void DeployedOrdinaryWithARow()
    {
        DropObjects();
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Between", "step.sql", "SELECT 1;");
        DeclareOrdinary();
        Deploy();
        Exec($"INSERT dbo.{Table} (id, v) VALUES (7, 501)");
    }

    private string Values() => Scalar($"SELECT STUFF((SELECT ',' + CONVERT(VARCHAR(20), v) FROM dbo.{Table} ORDER BY id FOR XML PATH('')), 1, 1, '')")?.ToString();

    [TestCase(false)]
    [TestCase(true)]
    public void AnOrdinaryColumnMadeComputedWithARefusedExpression_KeepsItsValuesAndDefault_AndTheCorrectedOneDeploys(bool legacyEncoding)
    {
        if (legacyEncoding) UseTheLegacyEncodingDatabase();
        DeployedOrdinaryWithARow();

        Declare("[no_such]*(3)");
        var refused = Deploy(expectSuccess: false);

        Assert.That(refused.Failure?.Error, Does.Contain("no_such"), "the server's own error is the failure: " + string.Join("\n", refused.Log));
        Assert.That(V(), Is.EqualTo("501"), "the column still holds its value");
        Exec($"INSERT dbo.{Table} (id) VALUES (8)");
        Assert.Multiple(() =>
        {
            Assert.That(Values(), Is.EqualTo("501,42"), "an insert that leaves the column out still gets the default");
            Assert.That(refused.Audit.Where(r => r.Action == "dropped" && r.ObjectName.Contains("[v]")), Is.Empty, "the summary does not say it was dropped");
        });

        Declare("[id]*(3)", index: ", { \"Name\": \"[IX_cpb_v]\", \"IndexColumns\": \"[v]\" }");
        var corrected = Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(Values(), Is.EqualTo("21,24"), "the corrected expression deploys");
            Assert.That(Count($"SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.{Table}') AND [name] = 'IX_cpb_v'"), Is.EqualTo(1), "with the index on it");
            Assert.That(corrected.Audit.Count(r => r.Action == "dropped" && r.ObjectType == "column" && r.ObjectName.Contains("[v]")), Is.EqualTo(1), "and the summary lists the column that went");
        });
        Assert.That(Deploy().Audit.Where(r => r.ObjectName.Contains("[v]")), Is.Empty, "a further deploy changes nothing");
    }

    [Test]
    public void AnOrdinaryColumnMadeComputed_WithTheScriptItsFunctionComesFromFailing_KeepsItsValues_AndTheResumedDeployChangesIt()
    {
        DeployedOrdinaryWithARow();

        Declare($"[dbo].[{Function}]([id])");
        WriteFile("Between", "step.sql", "SELECT * FROM cpb_no_such_table;");
        var stopped = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.Multiple(() =>
        {
            Assert.That(stopped.Failure, Is.Not.Null, "setup: the script stops the deploy: " + string.Join("\n", stopped.Log));
            Assert.That(V(), Is.EqualTo("501"), "the column still holds its value");
        });

        WriteFile("Between", "step.sql", $"CREATE FUNCTION dbo.{Function}(@n INT) RETURNS INT AS BEGIN RETURN @n * 5 END");
        Deploy(checkpointDir: _checkpointDir, resume: true);
        Assert.That(V(), Is.EqualTo("35"), "the resumed deploy, which skips the step that found the change, still makes it");
    }

    [Test]
    public void AnOrdinaryColumnMadeComputedByAFunctionThePackageCreatesInBetween_Deploys()
    {
        DeployedOrdinaryWithARow();

        WriteFile("Between", "step.sql", $"CREATE FUNCTION dbo.{Function}(@n INT) RETURNS INT AS BEGIN RETURN @n * 5 END");
        Declare($"[dbo].[{Function}]([id])");
        Deploy();

        Assert.That(V(), Is.EqualTo("35"));
    }

    // Views are created before the step that adds computed columns; a schema-bound one over the old column would stop its drop.
    [Test]
    public void ASchemaBoundViewOverTheColumn_DeploysInTheSameRun()
    {
        DropObjects();
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "AfterTablesObjects" }""", "Views");
        DeclareOrdinary();
        Deploy();
        Exec($"INSERT dbo.{Table} (id, v) VALUES (7, 501)");

        Declare("[id]*(3)");
        WriteFile("Views", $"dbo.{View}.sql", $"CREATE VIEW dbo.{View} WITH SCHEMABINDING AS SELECT id, v FROM dbo.{Table}");
        Deploy();

        Assert.That(Scalar($"SELECT v FROM dbo.{View}")?.ToString(), Is.EqualTo("21"));
    }

    // The function is not there for the first try, and the view is created over the old column before the second.
    [Test]
    public void ASchemaBoundViewOverTheColumn_AndAFunctionThePackageCreatesInBetween_DeployInTheSameRun()
    {
        DropObjects();
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "AfterTablesObjects" }, { "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Views", "Between");
        DeclareOrdinary();
        Deploy();
        Exec($"INSERT dbo.{Table} (id, v) VALUES (7, 501)");

        Declare($"[dbo].[{Function}]([id])");
        WriteFile("Between", "step.sql", $"CREATE FUNCTION dbo.{Function}(@n INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @n * 5 END");
        WriteFile("Views", $"dbo.{View}.sql", $"CREATE VIEW dbo.{View} WITH SCHEMABINDING AS SELECT id, v FROM dbo.{Table}");
        Deploy();

        Assert.That(Scalar($"SELECT v FROM dbo.{View}")?.ToString(), Is.EqualTo("35"));
    }

    // The old column is gone when the new one is added, so an expression that reads it is refused, not computed from it.
    [Test]
    public void AnOrdinaryColumnMadeComputedFromItself_IsRefusedWithItsValuesKept()
    {
        DeployedOrdinaryWithARow();

        Declare("[v]*(2)");
        var refused = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null);
            Assert.That(V(), Is.EqualTo("501"));
        });
    }

    // The first attempt dropped the column and then lost a lock wait; the second finds nothing to compare the declaration with.
    [Test]
    public void AStepRunAgainAfterItsDrop_StillAddsTheColumn()
    {
        DeployedWithARow();
        using var connection = OnTheTarget();
        Run(connection, ForgeKindler.SqlServerDroppedComputedColumnsTable);
        var (createTables, fillTables) = ForgeKindler.GetParseTableJsonPhases(Platform.SqlServer);
        Run(connection, createTables);
        Run(connection, "DECLARE @v_SQL NVARCHAR(MAX) = ''\nSET NOCOUNT ON\n" + fillTables, ("@TableDefinitions", $"[{Json("[id]*(3)")}]"), ("@UpdateFillFactor", false));
        Run(connection, "EXEC SchemaSmith.MissingTableAndColumnQuench @WhatIf = 0");

        Run(connection, $"INSERT #DroppedComputedColumns ([Schema], [TableName], [ColumnName], [Definition]) VALUES ('[dbo]', '[{Table}]', '[v]', 'AS ([id]*(2))'); ALTER TABLE dbo.{Table} DROP COLUMN v");
        Run(connection, $"EXEC SchemaSmith.ModifiedTableQuench @ProductName = '{ProductName}', @WhatIf = 0");
        Run(connection, $"EXEC SchemaSmith.MissingIndexesAndConstraintsQuench '{ProductName}', 0");

        Assert.That(V(), Is.EqualTo("21"));
    }

    // What failed the deploy may be another session's lock, and that session may still hold the table.
    [Test]
    public void PuttingAColumnBack_WaitsForASessionThatHoldsTheTable()
    {
        DeployedWithARow();
        using var connection = OnTheTarget();
        Run(connection, ForgeKindler.SqlServerDroppedComputedColumnsTable);
        Run(connection, $"INSERT #DroppedComputedColumns ([Schema], [TableName], [ColumnName], [Definition]) VALUES ('[dbo]', '[{Table}]', '[v]', 'AS ([id]*(2))'); ALTER TABLE dbo.{Table} DROP COLUMN v");
        using var holder = OnTheTarget();
        using var held = holder.BeginTransaction();
        using (var hold = holder.CreateCommand())
        {
            hold.Transaction = held;
            hold.CommandText = $"SELECT COUNT(*) FROM dbo.{Table} WITH (TABLOCKX, HOLDLOCK)";
            hold.ExecuteScalar();
        }

        var putBack = System.Threading.Tasks.Task.Run(() => Run(connection, "SET LOCK_TIMEOUT 200; EXEC SchemaSmith.PutBackComputedColumns"));
        Assert.That(putBack.Wait(1500), Is.False, "setup: the table is held, past the first lock timeout");
        held.Rollback();
        putBack.GetAwaiter().GetResult();

        Assert.That(V(), Is.EqualTo("14"));
    }

    private SqlConnection OnTheTarget()
    {
        var connection = new SqlConnection(TestConnection(MainDb));
        connection.Open();
        return connection;
    }

    private static void Run(SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        TransientRetry.Run(() => command.ExecuteNonQuery());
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
