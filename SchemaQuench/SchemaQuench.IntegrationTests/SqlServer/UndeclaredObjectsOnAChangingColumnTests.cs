// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// SQL Server refuses ALTER COLUMN under a check, a statistics object or a foreign key, so the deploy takes each off for the
/// change. One the package does not declare goes back when its drop setting is off, and stays off when it is on.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class UndeclaredObjectsOnAChangingColumnTests : ObjectScriptDeployFixture
{
    private const string Table = "uco_orders", Parent = "uco_customers", Check = "ck uco] dba", TableCheck = "ck_uco_dba_two", Statistic = "st uco] dba", Key = "fk_uco_dba";
    private const string KeepAll = "\"DropCheckConstraintsRemovedFromProduct\": false, \"DropStatisticsRemovedFromProduct\": false, \"DropForeignKeysRemovedFromProduct\": false,";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "UndeclaredObjectsOnAChangingColumnProduct";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec($"DROP TABLE IF EXISTS [dbo].[{Table}]");
        Exec($"DROP TABLE IF EXISTS [dbo].[{Parent}]");
    }

    private void WriteTables(string quantity, string settings = "", bool quantityNullable = false, string quantityCheck = null, bool withQuantity = true)
    {
        var column = withQuantity
            ? $", {{ \"Name\": \"[qty]\", \"DataType\": \"{quantity}\", \"Nullable\": {(quantityNullable ? "true" : "false")}{(quantityCheck == null ? "" : $", \"CheckExpression\": \"{quantityCheck}\"")} }}"
            : "";
        WriteFile("Tables", Parent + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Parent}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        WriteFile("Tables", Table + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Table}}]", {{settings}}
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[most]", "DataType": "INT", "Nullable": false },
                           { "Name": "[customer_id]", "DataType": "INT", "Nullable": {{(quantity == "INT" ? "false" : "true")}} }{{column}} ],
              "Indexes": [ { "Name": "[pk_{{Table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
    }

    private void DeployedWithARow(string settings = "", string quantityCheck = null)
    {
        WritePackage("");
        WriteTables("INT", settings, quantityCheck: quantityCheck);
        Deploy();
        Exec($"INSERT INTO [dbo].[{Parent}] (id) VALUES (1)");
        Exec($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (1, 5, 10, 1)");
    }

    private void AddUndeclaredObjects(string checkOptions = "")
    {
        Exec($"ALTER TABLE [dbo].[{Table}] {checkOptions} ADD CONSTRAINT [{Check.Replace("]", "]]")}] CHECK {(checkOptions == "" ? "" : "NOT FOR REPLICATION ")}([qty] > 0)");
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{TableCheck}] CHECK ([qty] <= [most])");
        Exec($"CREATE STATISTICS [{Statistic.Replace("]", "]]")}] ON [dbo].[{Table}] ([qty], [most]) WHERE ([qty] > 2)");
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{Key}] FOREIGN KEY ([customer_id]) REFERENCES [dbo].[{Parent}] ([id])");
    }

    private string Checks() => Scalar($"""
        SELECT ISNULL(STUFF((SELECT ' | ' + CASE WHEN is_system_named = 1 THEN '(unnamed)' ELSE name END + ' ' + definition + CASE WHEN is_disabled = 1 THEN ' disabled' ELSE '' END
               + CASE WHEN is_not_trusted = 1 THEN ' untrusted' ELSE '' END + CASE WHEN is_not_for_replication = 1 THEN ' nfr' ELSE '' END
          FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{Table}') ORDER BY definition FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 3, ''), '')
        """).ToString();

    private string Statistics() => Scalar($"""
        SELECT ISNULL(STUFF((SELECT ' | ' + s.name + ' ' + ISNULL(s.filter_definition, '') + ' '
               + STUFF((SELECT ',' + COL_NAME(c.object_id, c.column_id) FROM sys.stats_columns c WHERE c.object_id = s.object_id AND c.stats_id = s.stats_id ORDER BY c.stats_column_id FOR XML PATH('')), 1, 1, '')
          FROM sys.stats s WHERE s.object_id = OBJECT_ID('dbo.{Table}') AND s.user_created = 1 ORDER BY s.name FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 3, ''), '')
        """).ToString();

    private string QuantityType() => Scalar($"SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.{Table}') AND name = 'qty'")?.ToString();
    private long Keys() => Count($"SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('dbo.{Table}') AND name = '{Key}'");

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (SqlException) { return true; }
    }

    private const string BothChecks = Check + " ([qty]>(0)) | " + TableCheck + " ([qty]<=[most])", TheStatistic = Statistic + " ([qty]>(2)) qty,most";

    private static string ByText(string checks) => string.Join(" | ", checks.Split(" | ").OrderBy(c => c, System.StringComparer.Ordinal));

    [TestCase("BIGINT", false, false)]
    [TestCase("BIGINT", false, true)]
    [TestCase("SMALLINT", true, false)]
    public void WithDropsOff_AColumnChange_KeepsThem(string type, bool nullable, bool preventDrop)
    {
        var settings = preventDrop ? "" : KeepAll;
        DeployedWithARow(settings);
        AddUndeclaredObjects();
        WriteTables(type, settings, nullable);

        var run = Deploy(preventDrop: preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(QuantityType(), Is.EqualTo(type.ToLowerInvariant()), "the column is changed");
            Assert.That(ByText(Checks()), Is.EqualTo(ByText(BothChecks)));
            Assert.That(Statistics(), Is.EqualTo(TheStatistic));
            Assert.That(Keys(), Is.EqualTo(1));
            Assert.That(Refused($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (2, -1, 10, 1)"), Is.True, "a row the check forbids");
            Assert.That(Refused($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (3, 11, 10, 1)"), Is.True, "a row the table check forbids");
        });
        if (preventDrop)
        {
            var kept = run.Audit.Where(r => r.Action == "dropSuppressed").Select(r => r.ObjectName).ToList();
            Assert.Multiple(() =>
            {
                foreach (var name in new[] { Check, TableCheck, Statistic, Key })
                    Assert.That(kept.Count(k => k.EndsWith($".[{name.Replace("]", "]]")}]")), Is.EqualTo(1), $"{name} is listed once as kept: " + string.Join(", ", kept));
            });
        }

        var again = Deploy(preventDrop: preventDrop);

        Assert.That(again.Log.Where(l => l != null && (l.Contains("  Dropping") || l.Contains("  Altering") || l.Contains("  Creating")) && l.Contains(Table)), Is.Empty, "the next deploy has nothing to do");
    }

    // A row the check refuses is there already, so putting it back checked would stop the deploy.
    [TestCase(true)]
    [TestCase(false)]
    public void WithDropsOff_ACheckThatIsNotTrusted_ComesBackAsItWas(bool disabled)
    {
        DeployedWithARow(KeepAll);
        Exec($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (2, -1, 10, 1)");
        AddUndeclaredObjects("WITH NOCHECK");
        if (disabled) Exec($"ALTER TABLE [dbo].[{Table}] NOCHECK CONSTRAINT [{Check.Replace("]", "]]")}]");
        var before = Checks();
        WriteTables("BIGINT", KeepAll);

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(before, Does.Contain(disabled ? " disabled untrusted nfr" : "([qty]>(0)) untrusted nfr"), "set-up");
            Assert.That(QuantityType(), Is.EqualTo("bigint"));
            Assert.That(Checks(), Is.EqualTo(before));
            Assert.That(Refused($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (3, -1, 10, 1)"), Is.EqualTo(!disabled));
        });
    }

    [Test]
    public void WithDropsOn_AColumnChange_DropsThem()
    {
        DeployedWithARow();
        AddUndeclaredObjects();
        WriteTables("BIGINT");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(QuantityType(), Is.EqualTo("bigint"));
            Assert.That(Checks(), Is.Empty);
            Assert.That(Statistics(), Is.Empty);
            Assert.That(Keys(), Is.Zero);
        });
    }

    [Test]
    public void ThePreview_ChangesNothing()
    {
        DeployedWithARow(KeepAll);
        AddUndeclaredObjects();
        WriteTables("BIGINT", KeepAll);

        Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(QuantityType(), Is.EqualTo("int"));
            Assert.That(ByText(Checks()), Is.EqualTo(ByText(BothChecks)));
            Assert.That(Statistics(), Is.EqualTo(TheStatistic));
            Assert.That(Keys(), Is.EqualTo(1));
        });
    }

    // The column itself is dropped: what stands on it goes with it, whatever the settings say.
    [Test]
    public void WithDropsOff_ARemovedColumn_TakesThemWithIt()
    {
        DeployedWithARow(KeepAll);
        AddUndeclaredObjects();
        WriteTables("BIGINT", KeepAll, withQuantity: false);

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(QuantityType(), Is.Null);
            Assert.That(Checks(), Is.Empty);
            Assert.That(Statistics(), Is.Empty);
            Assert.That(Keys(), Is.EqualTo(1), "the key is on another column");
        });
    }

    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    public void WithDropsOff_ANamedCheckBesideTheColumnsOwn_IsKept(bool ownIsMissing, bool ownChanges, bool preventDrop)
    {
        var settings = preventDrop ? "" : KeepAll;
        DeployedWithARow(settings, "[qty] > 0");
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{TableCheck}] CHECK ([qty] <= 100)");
        if (ownIsMissing)
            Exec($"DECLARE @sql NVARCHAR(MAX) = (SELECT 'ALTER TABLE [dbo].[{Table}] DROP CONSTRAINT ' + QUOTENAME(name) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{Table}') AND is_system_named = 1); EXEC (@sql)");
        if (ownChanges) WriteTables("INT", settings, quantityCheck: "[qty] > 1");

        var run = Deploy(preventDrop: preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(ByText(Checks()), Is.EqualTo(ByText($"(unnamed) ([qty]>({(ownChanges ? 1 : 0)})) | {TableCheck} ([qty]<=(100))")));
            Assert.That(Refused($"INSERT INTO [dbo].[{Table}] (id, qty, most, customer_id) VALUES (2, 500, 10, 1)"), Is.True, "a row the kept check forbids");
            if (preventDrop)
                Assert.That(run.Audit.Count(r => r.Action == "dropSuppressed" && r.ObjectName.EndsWith($".[{TableCheck}]")), Is.EqualTo(1), run.DescribeAudit());
        });
    }

    [Test]
    public void WithDropsOff_ADeclaredColumnCheckThatWasGivenAName_IsTheColumnsOwn()
    {
        DeployedWithARow(KeepAll);
        Exec($"ALTER TABLE [dbo].[{Table}] ADD CONSTRAINT [{TableCheck}] CHECK ([qty] > 0)");
        WriteTables("INT", KeepAll, quantityCheck: "[qty] > 0");

        Deploy();

        Assert.That(Checks(), Is.EqualTo(TableCheck + " ([qty]>(0))"), "no second check with the same rule");
    }
}
