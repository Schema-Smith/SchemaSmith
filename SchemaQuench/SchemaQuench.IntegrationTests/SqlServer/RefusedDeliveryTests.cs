// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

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
    protected override void DisableTrigger(string name) => Exec($"ALTER TABLE {Table("row")} DISABLE TRIGGER [{name}]");
    protected override string SinglePrecisionType => "REAL";
    protected override string DoublePrecisionType => "FLOAT";
    // The MERGE follows the ALTER TABLEs in the script. Reading the table's own state from here would wait on them.
    protected override string WaitingSessionSql() => "SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID AND command = 'MERGE'";
    protected override string TriggerStates() =>
        $"{Scalar($"SELECT MIN([name] + '=' + CAST(is_disabled AS CHAR(1))) + ', ' + MAX([name] + '=' + CAST(is_disabled AS CHAR(1))) FROM [{MainDb}].sys.triggers WHERE [name] LIKE 'rfd[_]%'")}";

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

    [Test]
    public void AVariantValue_IsRefused() => AValueForAColumnADeliveryCannotWrite_IsRefused("SQL_VARIANT", "AS CAST(1 AS SQL_VARIANT)", "5");
}
