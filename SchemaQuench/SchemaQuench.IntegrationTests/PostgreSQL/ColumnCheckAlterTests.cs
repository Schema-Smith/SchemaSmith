// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using Npgsql;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A changed check on a column whose type changes is dropped before the column's change, which might not take the old
/// expression. The declared check goes back on in the same step's transaction, so stored rows it refuses leave the column
/// and its old check as they were.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ColumnCheckAlterTests : ObjectScriptDeployFixture
{
    private const string Table = "cca_orders", Named = "ck_cca_orders_v";

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "ColumnCheckAlterProduct";

    [SetUp]
    [TearDown]
    public void DropIt() => Exec($"DROP TABLE IF EXISTS public.{Table}");

    /// <param name="type">The column's type.</param>
    /// <param name="named">The named check's expression, or null for none.</param>
    /// <param name="column">The check written on the column, or null for none.</param>
    private void WriteTable(string type, string named, string column)
    {
        var columnCheck = column == null ? "" : $", \"CheckExpression\": \"{column}\"";
        var checks = named == null ? "" : $", \"CheckConstraints\": [ {{ \"Name\": \"{Named}\", \"Expression\": \"{named}\" }} ]";
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false },
                           { "Name": "v", "DataType": "{{type}}", "Nullable": false{{columnCheck}} } ],
              "Indexes": [ { "Name": "{{Table}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ]{{checks}} }
            """);
    }

    private void DeployedWithARow(string named, string column)
    {
        WritePackage("");
        WriteTable("NUMERIC(9,2)", named, column);
        Deploy();
        Exec($"INSERT INTO public.{Table} (id, v) VALUES (1, 5.25)");
    }

    private string ColumnType() =>
        Scalar($"SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.{Table}'::regclass AND attname = 'v'")?.ToString();

    private string Checks() =>
        Scalar($"SELECT string_agg(pg_get_constraintdef(oid), ' ' ORDER BY 1) FROM pg_constraint WHERE conrelid = 'public.{Table}'::regclass AND contype = 'c'")?.ToString();

    private bool Refused(string sql)
    {
        try { Exec(sql); return false; }
        catch (PostgresException) { return true; }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AColumnChange_WithACheckTheRowsBreak_KeepsTheColumnAndTheOldCheck(bool named)
    {
        DeployedWithARow(named ? "v > 0" : null, named ? null : "v > 0");
        WriteTable("NUMERIC(12,2)", named ? "v > 10" : null, named ? null : "v > 10");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the row breaks the declared check: " + string.Join(" | ", run.Log));
            Assert.That(ColumnType(), Is.EqualTo("numeric(9,2)"), "the column is as it was");
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (0)::numeric))"), "and so is its check");
            Assert.That(Refused($"INSERT INTO public.{Table} (id, v) VALUES (2, -1)"), Is.True, "which still refuses a row");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AColumnChange_WithACheckTheRowsFit_AltersTheColumnAndPutsTheDeclaredCheckOn(bool named)
    {
        DeployedWithARow(named ? "v > 0" : null, named ? null : "v > 0");
        WriteTable("NUMERIC(12,2)", named ? "v > 1" : null, named ? null : "v > 1");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(), Is.EqualTo("numeric(12,2)"));
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (1)::numeric))"), "one check, as declared");
            Assert.That(Deploy().Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType == "constraint"), "and the next deploy changes nothing");
        });
    }

    [Test]
    public void ThePreview_ShowsTheCheckOnce_AndChangesNothing()
    {
        DeployedWithARow(null, "v > 0");
        WriteTable("NUMERIC(12,2)", null, "v > 1");

        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Exactly(1).Contains("ADD CONSTRAINT \"CK_cca_orders_v\""), string.Join("\n", run.Log));
            Assert.That(ColumnType(), Is.EqualTo("numeric(9,2)"));
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (0)::numeric))"));
        });
    }

    // OnlineApply: the type change holds the table for its rewrite anyway, so the declared check goes back on validated in
    // the same transaction, as without OnlineApply.
    private static readonly System.Collections.Generic.Dictionary<string, string> Online = new() { ["OnlineApply"] = "Prefer" };

    private bool Validated() =>
        (bool)Scalar($"SELECT bool_and(convalidated) FROM pg_constraint WHERE conrelid = 'public.{Table}'::regclass AND contype = 'c'");

    [Test]
    public void Online_AColumnChange_WithACheckTheRowsFit_PutsTheDeclaredCheckOnValidated()
    {
        DeployedWithARow(null, "v > 0");
        WriteTable("NUMERIC(12,2)", null, "v > 1");

        var run = Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(ColumnType(), Is.EqualTo("numeric(12,2)"));
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (1)::numeric))"), "one check, as declared");
            Assert.That(Validated(), Is.True, "and validated");
            Assert.That(run.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectName == "public.cca_orders.CK_cca_orders_v" && r.Action == "created" && r.Mode == null),
                "not recorded as online: it was validated under the rewrite's lock");
        });
    }

    // red before: the declared check went on NOT VALID and its validation after the step failed, so the column had changed
    // and the old check was gone.
    [Test]
    public void Online_AColumnChange_WithACheckTheRowsBreak_KeepsTheColumnAndTheOldCheck()
    {
        DeployedWithARow(null, "v > 0");
        WriteTable("NUMERIC(12,2)", null, "v > 10");

        var run = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the row breaks the declared check: " + string.Join(" | ", run.Log));
            Assert.That(ColumnType(), Is.EqualTo("numeric(9,2)"), "the column is as it was");
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (0)::numeric))"), "and so is its check");
            Assert.That(Refused($"INSERT INTO public.{Table} (id, v) VALUES (2, -1)"), Is.True, "which still refuses a row");
            Assert.That(Refused($"INSERT INTO public.{Table} (id, v) VALUES (3, 3)"), Is.False, "and only the old rule holds");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AColumnChange_WithAChangedCheck_HasTheCheckOnBeforeTheScriptsBetweenTheSteps(bool online)
    {
        DeployedWithARow(null, "v > 0");
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Between", "needs-check.sql",
            "DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'CK_cca_orders_v') THEN RAISE EXCEPTION 'the check is missing between the table and key steps'; END IF; END $$;");
        WriteTable("NUMERIC(12,2)", null, "v > 1");

        var run = Deploy(expectSuccess: false, settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Null, "the script between the steps finds the check: " + string.Join(" | ", run.Log));
            Assert.That(Checks(), Is.EqualTo("CHECK ((v > (1)::numeric))"));
        });
    }
}
