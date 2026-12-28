// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
[TestFixture(160)]
[TestFixture(120)]
public class ExtractThenDeployTests(int compatibilityLevel) : ExtractThenDeploySharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    // Below level 130 there is no OPENJSON, so a Json delivery is converted to Xml. The level needs a database of its own.
    private readonly string _ownDb = compatibilityLevel == 160 ? null : "XtdLevel_" + System.Guid.NewGuid().ToString("N")[..8];
    protected override string MainDb => _ownDb ?? FixtureSetup.MainDb;

    protected override void BeforeConnecting()
    {
        if (_ownDb == null) return;
        RunOnMaster($"CREATE DATABASE [{_ownDb}]");
        RunOnMaster($"ALTER DATABASE [{_ownDb}] SET COMPATIBILITY_LEVEL = {compatibilityLevel}");
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        if (_ownDb == null) return;
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _ownDb);
    }

    // Text is compared by its bytes, and what the server pads, or stores in another form, still has to compare equal.
    [Test]
    public void RowsThatAreThereAsExtracted_AreNotUpdated([Values("Json", "Xml")] string encoding,
        [Values("CHAR(10)", "NCHAR(10)", "VARCHAR(10)", "NVARCHAR(10)", "BINARY(4)", "VARBINARY(4)", "XML", "TEXT", "GEOGRAPHY")] string type)
    {
        CreateTable("one", type, type.Contains("BINARY") ? "0x0100" : type == "XML" ? "'<a>1</a>'" : type == "GEOGRAPHY" ? "'POINT (1 2)'" : "'ab '", "delivery");
        if (RefusedByDataTongs(encoding, "delivery", [("one", null)])) return;
        Exec($"CREATE TRIGGER xtd_updated ON {Table(Prefix + "one")} AFTER UPDATE AS IF EXISTS (SELECT 1 FROM inserted) THROW 50000, 'a row was updated', 1");

        var run = Deploy(deliverData: true, updateTables: false, expectSuccess: false);

        Assert.That(Errors(run), Is.Empty);
    }

    [Test]
    public void AChangeOfOnlyTheSrid_IsDelivered()
    {
        CreateTable("one", "GEOGRAPHY", "geography::STGeomFromText('POINT (1 2)', 4326)", "delivery");
        Deliver("one", "Insert/Update", """[{"id":1,"n":5,"v":"POINT (1 2)","v.STSrid":4258}]""");

        Deploy(deliverData: true, updateTables: false);

        Assert.That(Scalar($"SELECT v.STSrid FROM {Table(Prefix + "one")} WHERE id = 1"), Is.EqualTo(4258));
    }

    private void RunOnMaster(string sql)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "ExtractThenDeployProduct";
    protected override string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
    protected override string Table(string name) => $"[{MainDb}].[dbo].[{name}]";
    protected override string SettingsSchema => "dbo";
    protected override bool ScriptsReadJson => compatibilityLevel >= 130;
}
