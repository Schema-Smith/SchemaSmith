// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class RefusedDeliveryTests : RefusedDeliverySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => OnTheLegacyEncodingDatabase ? FixtureSetup.LegacyEncodingDb : FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "RefusedDeliveryProduct";

    protected override string Identity(string name) => $"\"Schema\": \"dbo\", \"Name\": \"rfd_{name}\"";
    protected override string PrimaryKey(string name) => $"pk_rfd_{name}";
    protected override string Related(string name) => $"\"RelatedTableSchema\": \"dbo\", \"RelatedTable\": \"rfd_{name}\"";
    protected override string DateTimeType => "DATETIME2(0)";
    protected override string Table(string name) => $"[{MainDb}].[dbo].[rfd_{name}]";
    protected override string DropSql(string name) => $"IF OBJECT_ID(N'{Table(name)}', N'U') IS NOT NULL DROP TABLE {Table(name)}";

    protected override void CreateTrigger(string name) =>
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[{name}] ON [dbo].[rfd_row] AFTER INSERT AS RETURN'");
    protected override void CreateTriggerThatRefusesDeletes(string table) =>
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[rfd_kept_{table}] ON [dbo].[rfd_{table}] AFTER DELETE AS THROW 50000, ''kept'', 1'");
    protected override void DisableTrigger(string name) => Exec($"ALTER TABLE {Table("row")} DISABLE TRIGGER [{name}]");
    protected override string SinglePrecisionType => "REAL";
    protected override string DoublePrecisionType => "FLOAT";
    // The MERGE follows the ALTER TABLEs in the script. Reading the table's own state from here would wait on them.
    protected override string WaitingSessionSql() => "SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID AND command = 'MERGE'";
    protected override string TriggerStates() =>
        $"{Scalar($"SELECT MIN([name] + '=' + CAST(is_disabled AS CHAR(1))) + ', ' + MAX([name] + '=' + CAST(is_disabled AS CHAR(1))) FROM [{MainDb}].sys.triggers WHERE [name] LIKE 'rfd[_]%'")}";

    protected override void AllowUpdates() => Exec($"EXEC [{MainDb}].sys.sp_executesql N'DROP TRIGGER [dbo].[rfd_touched]'");

    // A statement that changes no row fires its triggers too.
    protected override void AssertRedeliveryTouchesNothing(System.Action redeliver, string table, int id)
    {
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE TRIGGER [dbo].[rfd_touched] ON [dbo].[rfd_row] AFTER UPDATE AS IF EXISTS (SELECT 1 FROM inserted) BEGIN ROLLBACK; RAISERROR(N''the row was updated'', 16, 1) END'");
        redeliver();
    }

    // Each spelling is the same moment with the same offset as the stored one, and a change of the offset alone is a change.
    [Test]
    public void ADateTimeOffset_IsNotUpdatedAgainByTheNextDelivery([Values] bool legacy, [Values(0, 3, 7)] int places)
    {
        if (legacy) UseTheLegacyEncodingDatabase();
        WritePackage("");
        WriteFile("Tables", "row.json", $$"""
            { {{Identity("row")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "DATETIMEOFFSET({{places}})", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("row")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "row.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "row.tabledata", """
            [ { "id": 1, "at": "2026-01-02T03:04:05+02:00" }, { "id": 2, "at": "2026-01-02T03:04:05Z" }, { "id": 3, "at": "2026-01-02 03:04:05.1234567 -05:30" }, { "id": 4, "at": null } ]
            """);
        Deploy(deliverData: true);

        AssertRedeliveryTouchesNothing(() => Deploy(deliverData: true), Table("row"), 1);

        AllowUpdates();
        WriteFile("", "row.tabledata", "[ { \"id\": 1, \"at\": \"2026-01-02T02:04:05+01:00\" } ]");
        Deploy(deliverData: true);
        Assert.That(Count($"SELECT DATEPART(tz, [at]) FROM {Table("row")} WHERE id = 1"), Is.EqualTo(60), "the new offset");
    }

    // The second value would be stored as "ab": a character the code page lacks is not always a question mark.
    [TestCase("modern", "При", "Insert")]
    [TestCase("legacy", "āb", "Insert/Update")]
    public void ACharacterItsColumnCannotStore_IsRefusedByName_AndNothingIsStored(string encoding, string value, string mergeType)
    {
        if (encoding == "legacy") UseTheLegacyEncodingDatabase();
        DeployWithOneRow();
        WriteTables(mergeType, $"[ {{ \"id\": 3, \"n\": 3 }}, {{ \"id\": 2, \"u\": 2, \"n\": 2, \"s\": \"{value}\" }} ]");

        var run = Deploy(expectSuccess: false, deliverData: true,
            settings: new System.Collections.Generic.Dictionary<string, string> { ["Target:CompatEncoding"] = encoding });

        var error = System.Linq.Enumerable.FirstOrDefault(run.Log, l => l != null && l.Contains("Error delivering"));
        Assert.That(error, Is.Not.Null, "the delivery must fail");
        Assert.Multiple(() =>
        {
            Assert.That(error, Does.Contain("The refused row: id = 2, row 2 of 2, column s. None of this delivery's rows were stored."));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")}"), Is.EqualTo(1));
        });
    }

    // SQL Server 2014 and earlier have no OPENJSON, so the same rows are read as XML.
    [Test]
    public void AnInsertOnlyRow_KeepsItsReference_WhenRowsAreReadAsXml()
    {
        UseTheLegacyEncodingDatabase();
        AnInsertOnlyChildAndItsParentArrive();
    }

    // INFORMATION_SCHEMA does not show what a key on a unique index references, so the child's rows were deleted with exit code 0.
    [Test]
    public void AKeyThatCascadesFromAUniqueIndex_IsRefusedByName_AndTheChildKeepsItsRows()
    {
        DeployWithOneRow();
        Exec($"CREATE UNIQUE INDEX ux_rfd_ref ON {Table("row")} (n)");
        Exec($"EXEC [{MainDb}].sys.sp_executesql N'CREATE SCHEMA [rfd_other]'");
        try
        {
            Exec($"CREATE TABLE [{MainDb}].[rfd_other].[kid] (id INT PRIMARY KEY, n INT NOT NULL CONSTRAINT fk_rfd_ux REFERENCES [dbo].[rfd_row] (n) ON DELETE CASCADE)");
            Exec($"INSERT INTO [{MainDb}].[rfd_other].[kid] VALUES (7, 1)");
            WriteTables("Insert/Update/Delete", "[ { \"id\": 2, \"u\": 2, \"n\": 2 } ]");

            foreach (var whatIf in new[] { true, false })
            {
                var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

                Assert.That(run.Log, Has.Some.Contains("[fk_rfd_ux] on [rfd_other].[kid] with ON DELETE CASCADE"), $"whatIf {whatIf}: {string.Join("\n", run.Log)}");
                Assert.That(Count($"SELECT COUNT(*) FROM [{MainDb}].[rfd_other].[kid]"), Is.EqualTo(1), $"whatIf {whatIf}");
                Assert.That(Count($"SELECT COUNT(*) FROM {Table("row")} WHERE id = 1"), Is.EqualTo(1), $"whatIf {whatIf}");
            }
        }
        finally
        {
            Exec($"IF OBJECT_ID(N'[{MainDb}].[rfd_other].[kid]') IS NOT NULL DROP TABLE [{MainDb}].[rfd_other].[kid]");
            Exec($"EXEC [{MainDb}].sys.sp_executesql N'DROP SCHEMA [rfd_other]'");
        }
    }

    // An edge constraint can cascade as a foreign key does: the edges of a deleted node go with it.
    [Test]
    public void ANodeTableWithACascadingEdgeConstraint_IsRefusedByName_AndTheEdgesStay()
    {
        NeedsEdgeConstraints();
        WritePackage("");
        WriteFile("Tables", "node.json", """
            { "Schema": "dbo", "Name": "rfd_node", "GraphType": "Node", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_rfd_node", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "node.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("Tables", "edge.json", """
            { "Schema": "dbo", "Name": "rfd_edge", "GraphType": "Edge", "Columns": [],
              "EdgeConstraints": [ { "Name": "ec_rfd", "Clauses": [ { "FromTable": "dbo.rfd_node", "ToTable": "dbo.rfd_node" } ], "DeleteAction": "CASCADE" } ] }
            """);
        WriteFile("", "node.tabledata", "[ { \"id\": 1 }, { \"id\": 2 }, { \"id\": 3 } ]");
        try
        {
            Deploy();
            Exec("INSERT INTO dbo.rfd_node (id) VALUES (1), (2), (3); INSERT INTO dbo.rfd_edge ($from_id, $to_id) SELECT a.$node_id, b.$node_id FROM dbo.rfd_node a, dbo.rfd_node b WHERE a.id = 1 AND b.id IN (2, 3)");
            WriteFile("", "node.tabledata", "[ { \"id\": 1 }, { \"id\": 2 } ]");
            foreach (var whatIf in new[] { true, false })
            {
                var run = Deploy(expectSuccess: false, whatIf: whatIf, deliverData: true, updateTables: false);

                Assert.That(run.Log, Has.Some.Contains("Table [dbo].[rfd_node] uses MergeType=Insert/Update/Delete but is referenced by edge constraint [ec_rfd] on [dbo].[rfd_edge] with ON DELETE CASCADE"), string.Join("\n", run.Log));
                Assert.That((Count("SELECT COUNT(*) FROM dbo.rfd_node"), Count("SELECT COUNT(*) FROM dbo.rfd_edge")), Is.EqualTo((3, 2)), $"whatIf {whatIf}");
            }
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS dbo.rfd_edge");
            Exec("DROP TABLE IF EXISTS dbo.rfd_node");
        }
    }

    // The deploy does not find a table whose name the code page changed, so the preview may not say it would be delivered.
    // A letter the code page has, or a table that has the name as declared, is no reason to refuse.
    [TestCase("rfd_\u0416", false, false)]
    [TestCase("rfd_\u0416", true, true)]
    [TestCase("rfd_\u00C9", false, true)]
    public void ATableWhoseNameTheCodePageChanges_IsRefusedInAPreviewAsInADeploy(string name, bool madeByHand, bool delivered)
    {
        WritePackage("");
        WriteFile("Tables", "folded.json", $$"""
            { "Schema": "dbo", "Name": "{{name}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_rfd_folded", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "folded.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "folded.tabledata", "[ { \"id\": 1 } ]");
        try
        {
            if (madeByHand) Exec($"CREATE TABLE dbo.[{name}] (id INT NOT NULL CONSTRAINT pk_rfd_folded PRIMARY KEY)");
            foreach (var whatIf in new[] { true, false, true })
            {
                var run = Deploy(whatIf: whatIf, expectSuccess: delivered, deliverData: true, updateTables: !madeByHand);
                var log = string.Join("\n", run.Log);

                if (delivered) Assert.That(log, Does.Contain((whatIf ? "Would DELIVER: dbo." : "Delivering dbo.") + name), $"whatIf {whatIf}");
                else Assert.That(log, Does.Contain($"the table {name} was not found").And.Not.Contain("Would DELIVER"), $"whatIf {whatIf}");
            }
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS dbo.[{name}]");
            Exec("DROP TABLE IF EXISTS dbo.[rfd_?]");
        }
    }

    private void NeedsEdgeConstraints()
    {
        if (Count("SELECT COUNT(*) FROM sys.all_objects WHERE [name] = 'edge_constraints'") == 0) Assert.Ignore("Edge constraints need SQL Server 2019.");
    }

    // Deleting a node takes its edges on either end of the constraint.
    [TestCase("CASCADE", 1)]
    [TestCase("NO ACTION", 0)]
    public void AnEdgeConstraintIsFound_FromBothItsNodeTables(string action, int errors)
    {
        NeedsEdgeConstraints();
        try
        {
            Exec("CREATE TABLE dbo.rfd_node (id INT) AS NODE; CREATE TABLE dbo.rfd_node2 (id INT) AS NODE");
            Exec($"CREATE TABLE dbo.rfd_edge (CONSTRAINT ec_rfd CONNECTION (dbo.rfd_node TO dbo.rfd_node2, dbo.rfd_node2 TO dbo.rfd_node) ON DELETE {action}) AS EDGE");
            Exec($"CREATE TABLE dbo.rfd_edge2 (CONSTRAINT ec_rfd2 CONNECTION (dbo.rfd_node TO dbo.rfd_node2) ON DELETE {action}) AS EDGE");
            using var command = Connection.CreateCommand();

            foreach (var node in new[] { "rfd_node", "rfd_node2" })
                Assert.That(Schema.Delivery.DataDeliveryProcessor.ValidateDeleteCascade(command, "SqlServer", MainDb, [("dbo", node)]), Has.Count.EqualTo(2 * errors), node);
        }
        finally
        {
            foreach (var table in new[] { "rfd_edge", "rfd_edge2", "rfd_node", "rfd_node2" }) Exec($"DROP TABLE IF EXISTS dbo.{table}");
        }
    }

    // A table that is not found has no foreign keys, so the delete would go ahead.
    [Test]
    public void ACascadeIsFound_WhateverTheTableIsCalled([Values("rfd_\u0416", "rfd_a]b", "rfd_a'b")] string name)
    {
        var quoted = $"[dbo].[{name.Replace("]", "]]")}]";
        Connection.ChangeDatabase(MainDb);
        try
        {
            Exec($"CREATE TABLE {quoted} (id INT PRIMARY KEY)");
            Exec($"CREATE TABLE [dbo].[rfd_kid] (id INT CONSTRAINT fk_rfd_named REFERENCES {quoted} (id) ON DELETE CASCADE)");
            using var command = Connection.CreateCommand();

            Assert.That(Schema.Delivery.DataDeliveryProcessor.ValidateDeleteCascade(command, "SqlServer", MainDb, [("dbo", quoted[6..])]), Has.One.Contains("[fk_rfd_named] on [dbo].[rfd_kid]"));
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS [dbo].[rfd_kid]");
            Exec($"DROP TABLE IF EXISTS {quoted}");
        }
    }

    // Below compatibility level 130 every delivery is read as XML, whose decoder returned NULL for what it could not read.
    [Test]
    public void ABinaryValueThatIsNotBase64_IsRefusedOnAnOldDatabaseToo([Values("Json", "Xml")] string encoding)
    {
        UseTheLegacyEncodingDatabase();
        ABinaryValueThatIsNotBase64_IsRefused_AndTheBytesStay(encoding);
    }

    [Test]
    public void AVariantValue_IsRefused() => AValueForAColumnADeliveryCannotWrite_IsRefused("SQL_VARIANT", "AS CAST(1 AS SQL_VARIANT)", "5");
}
