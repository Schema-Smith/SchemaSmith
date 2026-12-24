// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class DriftTests : DriftSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "DriftProduct";

    protected override string TableJson(string table, params string[] columns) => $$"""
        { "Schema": "[dbo]", "Name": "[{{table}}]",
          "Columns": [ { "Name": "[id]", "DataType": "INT IDENTITY(1, 1)", "Nullable": false }{{string.Concat(columns.Select(c => $", {{ \"Name\": \"[{c}]\", \"DataType\": \"INT\", \"Nullable\": true }}"))}} ],
          "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
        """;
    protected override string TableFileName(string table) => $"dbo.{table}.json";
    protected override string QualifiedColumn(string table, string column) => $"dbo.{table}.{column}";
    protected override string DropTable(string table) => $"DROP TABLE IF EXISTS dbo.{table}";
    protected override string DropColumn(string table, string column) => $"ALTER TABLE dbo.{table} DROP COLUMN {column}";
    protected override string AddColumnAndIndex(string table, string column, string index) =>
        $"ALTER TABLE dbo.{table} ADD {column} INT NULL; CREATE INDEX {index} ON dbo.{table} (a)";
    protected override string PackageName(string table, string part) => $"[dbo].[{table}].[{part}]";
    protected override string ViewScript(string view, int value) => $"CREATE OR ALTER VIEW dbo.{view} AS SELECT {value} AS x";
    protected override string DropView(string view) => $"DROP VIEW IF EXISTS dbo.{view}";
    protected override string StampTable => "[SchemaSmith].[KindleStamp]";
    protected override string DropAHelper => "DROP PROCEDURE [SchemaSmith].[ModifiedTableQuench]";
    protected override (string Script1, string Script2, string DataType, string Drop)? ScriptedType => (
        "IF TYPE_ID('dbo.drift_money') IS NULL EXEC('CREATE TYPE dbo.drift_money FROM decimal(10, 2) NULL')",
        "IF TYPE_ID('dbo.drift_money') IS NULL EXEC('CREATE TYPE dbo.drift_money FROM decimal(12, 2) NULL')",
        "[dbo].[drift_money]", "DROP TYPE IF EXISTS dbo.drift_money");

    // #508 inside a drift check: with no map row to say the reworded CHECK is the one deployed, the scratch-copy probe
    // decides -- and inside the drift transaction it must run as a savepoint, not give up (which read as drift).
    [Test]
    public void Tier1_ACheckTheEngineRewords_IsNotDrift_WhenOnlyTheProbeCanTell()
    {
        const string table = "drift_ck";
        Exec(DropTable(table));
        WritePackage("");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
        WriteFile("Tables", TableFileName(table), $$"""
            { "Schema": "[dbo]", "Name": "[{{table}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[PK_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "CheckConstraints": [ { "Name": "[CK_{{table}}_a]", "Expression": "a > 0" } ] }
            """);
        try
        {
            Deploy();
            Exec($"DELETE FROM SchemaSmith.ExpressionMap WHERE ObjectTable = '{table}'");
            var run = RunDrift();
            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
                Assert.That(run.Report?.Drifted, Is.False, run.Describe());
            });
        }
        finally
        {
            Exec(DropTable(table));
        }
    }

    // A database kindled with the legacy (XML) helper set: a run without kindling that checks the helpers has to detect the
    // encoding, or it expects the JSON set's stamp and refuses the target on every run, and hands the XML helpers JSON.
    [Test]
    public void WithoutKindling_OnALegacyEncodingDatabase_TheDeployGoesAhead()
    {
        var legacy = new System.Collections.Generic.Dictionary<string, string> { ["Target:CompatEncoding"] = "legacy" };
        try
        {
            Deploy(settings: legacy, keepLegacyHelpers: true);
            WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b", "c"));
            var deploy = RunDrift("", new System.Collections.Generic.Dictionary<string, string>(legacy) { ["KindleTheForge"] = "false" });
            Assert.Multiple(() =>
            {
                Assert.That(deploy.ExitCode, Is.EqualTo(0), deploy.Describe());
                Assert.That(Scalar($"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.{Table}') AND name = 'c'"), Is.EqualTo(1), deploy.Describe());
            });
        }
        finally
        {
            WriteFile("Tables", TableFileName(Table), TableJson(Table, "a", "b"));
            Deploy();
        }
    }

    // As on PostgreSQL: a drift check on the helpers already there runs in no transaction, so the expression map's
    // preview writes are put back, not left.
    [Test]
    public void ADriftCheckOnTheHelpersAlreadyThere_LeavesTheExpressionMapAsItWas()
    {
        const string t = "drift_adopt";
        Exec($"DROP TABLE IF EXISTS dbo.[{t}]");
        Exec($"CREATE TABLE dbo.[{t}] ([Id] INT NOT NULL, [ParkedReason] VARCHAR(40) NULL, CONSTRAINT [CK_{t}_Parked] CHECK ([ParkedReason] IN ('A', 'B')))");
        try
        {
            WriteFile("Tables", $"dbo.{t}.json", $$"""
                { "Schema": "[dbo]", "Name": "[{{t}}]",
                  "Columns": [ { "Name": "[Id]", "DataType": "INT", "Nullable": false }, { "Name": "[ParkedReason]", "DataType": "VARCHAR(40)", "Nullable": true } ],
                  "CheckConstraints": [ { "Name": "[CK_{{t}}_Parked]", "Expression": "[ParkedReason] IN ('A', 'B')" } ] }
                """);

            var run = RunDrift(settings: NoKindle);

            Assert.Multiple(() =>
            {
                Assert.That(run.Log, Has.Some.Contains("on a scratch copy"), "setup: the check verified the expression, so it wrote for the preview; " + run.Describe());
                Assert.That(Count($"SELECT COUNT(*) FROM SchemaSmith.ExpressionMap WHERE ObjectTable = '{t}'"), Is.Zero, "the drift check left rows in the expression map");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.[{t}]");
            Exec($"DELETE FROM SchemaSmith.ExpressionMap WHERE ObjectTable = '{t}'");
        }
    }

    // A refusal inside the check's transaction is the only error the run logs, and the changes found before it stay in the
    // report.
    [Test]
    public void Tier1_ATableTheDeployWouldRefuse_IsTheOnlyError_AndTheChangesAlreadyFoundAreReported()
    {
        Exec("DROP VIEW IF EXISTS dbo.drift_bound; DROP TABLE IF EXISTS dbo.drift_refused");
        Exec("CREATE TABLE dbo.drift_refused (id INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_drift_refused PRIMARY KEY, a BIGINT NULL)");
        Exec("EXEC('CREATE VIEW dbo.drift_bound WITH SCHEMABINDING AS SELECT a FROM dbo.drift_refused')");
        try
        {
            WriteFile("Tables", TableFileName("drift_refused"), TableJson("drift_refused", "a"));
            WriteFile("Tables", TableFileName("drift_missing"), TableJson("drift_missing", "a"));

            var run = RunDrift();

            Assert.Multiple(() =>
            {
                Assert.That(run.DriftTier, Is.EqualTo(1), "setup: the check ran inside its transaction");
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("Column change blocked by SCHEMABINDING"), "the refusal is logged");
                Assert.That(run.Log, Has.None.Contains("Transaction count after EXECUTE").And.None.Contains("Could not find stored procedure")
                    .And.None.Contains("Invalid object name"), "the check's transaction ended early");
                Assert.That(run.Report?.Targets.SelectMany(t => t.Changes).Select(c => c.ObjectName), Has.Some.EqualTo("[dbo].[drift_missing]"),
                    "a change found before the refusal is missing from the report");
            });
        }
        finally
        {
            Exec("DROP VIEW IF EXISTS dbo.drift_bound; DROP TABLE IF EXISTS dbo.drift_refused");
        }
    }
}
