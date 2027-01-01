// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// SQL Server refuses ALTER COLUMN while a check is on the column, so a check there is dropped for the column's change.
/// It is dropped, the column altered and the declared check added back in one transaction: stored rows the declared
/// check refuses leave the column and its old check as they were. SQL Server only: the other engines change a column's
/// type with its checks in place.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class ColumnCheckAlterTests : ObjectScriptDeployFixture
{
    private const string Table = "cca_orders", Named = "ck_cca_orders_v";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ColumnCheckAlterProduct";

    private string Qualified => $"[{MainDb}].[dbo].[{Table}]";

    [SetUp]
    [TearDown]
    public void DropIt()
    {
        Exec("IF OBJECT_ID(N'dbo.cca_filter') IS NOT NULL DROP SECURITY POLICY [dbo].[cca_filter]");
        Exec("DROP FUNCTION IF EXISTS [dbo].[fn_cca_pred]");
        Exec($"IF OBJECT_ID(N'{Qualified}', N'U') IS NOT NULL DROP TABLE {Qualified}");
    }

    /// <param name="type">The column's type.</param>
    /// <param name="named">The named check's expression, or null for none.</param>
    /// <param name="column">The check written on the column, or null for none.</param>
    /// <param name="online">The table's OnlineApply, or null for none.</param>
    private void WriteTable(string type, string named, string column, string online = null)
    {
        var columnCheck = column == null ? "" : $", \"CheckExpression\": \"{column}\"";
        var checks = named == null ? "" : $", \"CheckConstraints\": [ {{ \"Name\": \"[{Named}]\", \"Expression\": \"{named}\" }} ]";
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]",{{(online == null ? "" : $" \"OnlineApply\": \"{online}\",")}}
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[v]", "DataType": "{{type}}", "Nullable": false{{columnCheck}} } ],
              "Indexes": [ { "Name": "[pk_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ]{{checks}} }
            """);
    }

    private void DeployedWithARow(string named, string column)
    {
        WritePackage("");
        WriteTable("DECIMAL(9,2)", named, column);
        Deploy();
        Exec($"INSERT INTO {Qualified} (id, v) VALUES (1, 5.25)");
    }

    private long Precision() => Count($"SELECT precision FROM [{MainDb}].sys.columns WHERE [object_id] = OBJECT_ID(N'{Qualified}') AND [name] = 'v'");

    private string Checks() => Scalar(
        $"SELECT STUFF((SELECT ' ' + definition FROM [{MainDb}].sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'{Qualified}') ORDER BY definition FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')")?.ToString();

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    // Two unnamed checks on the column, neither the declared one: the column ends with the declared check once.
    [Test]
    public void AChangedColumnCheck_WithTwoUnnamedChecksOnTheColumn_IsAddedOnce()
    {
        DeployedWithARow(null, "[v] > 0");
        Exec($"ALTER TABLE {Qualified} ADD CHECK ([v] > -5)");
        Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'{Qualified}') AND parent_column_id <> 0"), Is.EqualTo(2), "two checks on the column: " + Checks());

        WriteTable("DECIMAL(9,2)", null, "[v] > -10");
        Deploy();

        Assert.That(Checks(), Is.EqualTo("([v]>(-10))"), "the declared check, once");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AColumnChange_WithACheckTheRowsBreak_KeepsTheColumnAndTheOldCheck(bool named)
    {
        DeployedWithARow(named ? "[v] > 0" : null, named ? null : "[v] > 0");
        WriteTable("DECIMAL(12,2)", named ? "[v] > 10" : null, named ? null : "[v] > 10");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the row breaks the declared check: " + string.Join(" | ", run.Log));
            Assert.That(Precision(), Is.EqualTo(9), "the column is as it was");
            Assert.That(Checks(), Is.EqualTo("([v]>(0))"), "and so is its check");
            Assert.That(Refused($"INSERT INTO {Qualified} (id, v) VALUES (2, -1)"), Is.True, "which still refuses a row");
        });
    }

    // Under Require the change runs online, outside a transaction, so rows the declared check refuses must stop it before
    // anything is dropped. Under Prefer the change and its check are one transaction, which goes back whole.
    [TestCase(true, "Require")]
    [TestCase(false, "Require")]
    [TestCase(true, "Prefer")]
    [TestCase(false, "Prefer")]
    public void Online_AColumnChange_WithACheckTheRowsBreak_KeepsTheColumnAndTheOldCheck(bool named, string online)
    {
        DeployedWithARow(named ? "[v] > 0" : null, named ? null : "[v] > 0");
        WriteTable("DECIMAL(12,2)", named ? "[v] > 10" : null, named ? null : "[v] > 10", online: online);

        if (online == "Require")
            Assert.That(Deploy(whatIf: true).WouldFail(), Is.EqualTo((named ? $"constraint [dbo].[{Table}].[{Named}]" : $"column [dbo].[{Table}].[v]") + ": 1 row(s) break it"));
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the row breaks the declared check: " + string.Join(" | ", run.Log));
            if (online == "Require")
                Assert.That(run.Log, Has.Some.Contains((named ? $"Check constraint [dbo].[{Table}].[{Named}]" : $"Check on column [dbo].[{Table}].[v]") +
                                                       " as declared: 1 row(s) break it"), "the log names the check and the count");
            Assert.That(Precision(), Is.EqualTo(9), "the column is as it was");
            Assert.That(Checks(), Is.EqualTo("([v]>(0))"), "and so is its check");
            Assert.That(Refused($"INSERT INTO {Qualified} (id, v) VALUES (2, -1)"), Is.True, "which still refuses a row");
        });
    }

    [TestCase(true, "Require")]
    [TestCase(false, "Require")]
    [TestCase(true, "Prefer")]
    [TestCase(false, "Prefer")]
    public void Online_AColumnChange_WithACheckTheRowsFit_AltersTheColumnAndPutsTheDeclaredCheckOn(bool named, string online)
    {
        DeployedWithARow(named ? "[v] > 0" : null, named ? null : "[v] > 0");
        WriteTable("DECIMAL(12,2)", named ? "[v] > 1" : null, named ? null : "[v] > 1", online: online);

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Precision(), Is.EqualTo(12));
            Assert.That(Checks(), Is.EqualTo("([v]>(1))"), "one check, as declared");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AColumnChange_WithACheckTheRowsFit_AltersTheColumnAndPutsTheDeclaredCheckOn(bool named)
    {
        DeployedWithARow(named ? "[v] > 0" : null, named ? null : "[v] > 0");
        WriteTable("DECIMAL(12,2)", named ? "[v] > 1" : null, named ? null : "[v] > 1");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Precision(), Is.EqualTo(12));
            Assert.That(Checks(), Is.EqualTo("([v]>(1))"), "one check, as declared");
            Assert.That(run.Log, Has.Some.Contains($"Altering the columns of [dbo].[{Table}] with their check constraints in one transaction"));
        });
    }

    [Test]
    public void AColumnChange_WithAnUnchangedCheck_PutsItBackBeforeTheScriptsBetweenTheSteps()
    {
        DeployedWithARow("[v] > 0", null);
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Between", "needs-check.sql",
            $"IF OBJECT_ID(N'dbo.{Named}', N'C') IS NULL RAISERROR('the check is missing between the table and key steps', 16, 1);");
        WriteTable("DECIMAL(12,2)", "[v] > 0", null);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, "the script between the steps finds the check: " + string.Join(" | ", run.Log));
            Assert.That(Precision(), Is.EqualTo(12));
            Assert.That(Checks(), Is.EqualTo("([v]>(0))"));
            Assert.That(Deploy().Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType == "constraint"), "and the next deploy changes nothing");
        });
    }

    [Test]
    public void ThePreview_ShowsTheUnit_AndChangesNothing()
    {
        DeployedWithARow(null, "[v] > 0");
        WriteTable("DECIMAL(12,2)", null, "[v] > 1");

        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"Altering the columns of [dbo].[{Table}] with their check constraints in one transaction"));
            Assert.That(Precision(), Is.EqualTo(9));
            Assert.That(Checks(), Is.EqualTo("([v]>(0))"));
        });
    }

    // A schema-bound policy reading the column is taken off for the column's change and put back afterwards; a refused
    // unit must still put it back, or the table loses its row filter for good.
    [Test]
    public void AColumnChange_WithACheckTheRowsBreak_UnderARowFilterPolicy_KeepsThePolicy()
    {
        DeployedWithARow("[v] > 0", null);
        Exec("EXEC(N'CREATE FUNCTION dbo.fn_cca_pred(@v DECIMAL(12,2)) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @v >= 0')");
        Exec("EXEC(N'CREATE SECURITY POLICY dbo.cca_filter ADD FILTER PREDICATE dbo.fn_cca_pred(v) ON dbo.cca_orders WITH (STATE = ON, SCHEMABINDING = ON)')");
        WriteTable("DECIMAL(12,2)", "[v] > 10", null);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the row breaks the declared check: " + string.Join(" | ", run.Log));
            Assert.That(Precision(), Is.EqualTo(9), "the column is as it was");
            Assert.That(Checks(), Is.EqualTo("([v]>(0))"), "and so is its check");
            Assert.That(Count("SELECT COUNT(*) FROM sys.security_policies WHERE [name] = 'cca_filter' AND is_enabled = 1"), Is.EqualTo(1),
                "the row filter is back: " + string.Join(" | ", run.Log));
        });
    }
}
