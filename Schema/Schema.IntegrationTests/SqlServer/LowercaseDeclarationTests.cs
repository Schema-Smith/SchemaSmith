// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// GraphType, EncryptionType and an XML index's SecondaryIndexType are read in any case. The suite's database is
/// case-sensitive (<see cref="ForeignCollation"/>), where a value compared exactly would deploy as something else:
/// "node" as an ordinary table, "none" as an encrypted column with no key, "path" as a change on every deploy.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class LowercaseDeclarationTests
{
    private IDbConnection _connection;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
        DropOwnObjects();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        if (_connection == null) return;
        try { DropOwnObjects(); }
        finally { _connection.Dispose(); }
    }

    private void DropOwnObjects() =>
        Exec(@"IF OBJECT_ID('dbo.LcNode', 'U') IS NOT NULL DROP TABLE dbo.LcNode;
               IF OBJECT_ID('dbo.LcPlainCol', 'U') IS NOT NULL DROP TABLE dbo.LcPlainCol;
               IF OBJECT_ID('dbo.LcXml', 'U') IS NOT NULL DROP TABLE dbo.LcXml;
               DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = 'LowercaseTest';");

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? -1 : Convert.ToInt64(r);
    }

    private void Deploy(string json) =>
        Exec("EXEC SchemaSmith.TableQuench @ProductName = 'LowercaseTest', " + $"@TableDefinitions = N'{json.Replace("'", "''")}'");

    [Test]
    public void ALowercaseGraphType_CreatesThatKindOfTable_AndRedeploysCleanly()
    {
        Assert.That(Scalar("SELECT CASE WHEN 'a' = 'A' THEN 0 ELSE 1 END"), Is.EqualTo(1), "the suite's database must be case-sensitive");
        const string json = "[{ \"Schema\": \"dbo\", \"Name\": \"LcNode\", \"GraphType\": \"node\", \"Columns\": [ { \"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false } ] }]";

        Deploy(json);
        Assert.DoesNotThrow(() => Deploy(json), "a second deploy compares the declared kind with the live one");

        Assert.That(Scalar("SELECT CONVERT(INT, is_node) FROM sys.tables WHERE name = 'LcNode'"), Is.EqualTo(1));
    }

    [Test]
    public void ALowercaseNoneEncryptionType_CreatesAPlainColumn_AndRedeploysCleanly()
    {
        const string json = "[{ \"Schema\": \"dbo\", \"Name\": \"LcPlainCol\", \"Columns\": [ { \"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false },"
                            + " { \"Name\": \"Secret\", \"DataType\": \"NVARCHAR(50)\", \"Nullable\": true, \"EncryptionType\": \"none\" } ] }]";

        Deploy(json);
        Assert.DoesNotThrow(() => Deploy(json));

        Assert.That(Scalar("SELECT COUNT(*) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.LcPlainCol') AND name = 'Secret' AND encryption_type IS NULL"),
            Is.EqualTo(1), "the column exists and is not encrypted");
    }

    [Test]
    public void ALowercaseSecondaryIndexType_IsLeftAloneOnRedeploy()
    {
        const string json = "[{ \"Schema\": \"dbo\", \"Name\": \"LcXml\", \"Columns\": [ { \"Name\": \"id\", \"DataType\": \"INT\", \"Nullable\": false },"
                            + " { \"Name\": \"doc\", \"DataType\": \"XML\", \"Nullable\": true } ],"
                            + " \"Indexes\": [ { \"Name\": \"pk_LcXml\", \"PrimaryKey\": true, \"Unique\": true, \"Clustered\": true, \"IndexColumns\": \"id\" } ],"
                            + " \"XmlIndexes\": [ { \"Name\": \"pxml_LcXml\", \"IsPrimary\": true, \"Column\": \"doc\" },"
                            + " { \"Name\": \"sxml_LcXml\", \"IsPrimary\": false, \"Column\": \"doc\", \"PrimaryIndex\": \"pxml_LcXml\", \"SecondaryIndexType\": \"path\" } ] }]";
        // A secondary XML index is an index on its primary's internal node table, so dropping and recreating it
        // moves that table's modify_date.
        const string nodeTableModified = "SELECT DATEDIFF_BIG(MILLISECOND, '2000-01-01', it.modify_date) FROM sys.internal_tables it "
                                         + "JOIN sys.indexes i ON i.[object_id] = it.parent_object_id AND i.index_id = it.parent_minor_id "
                                         + "WHERE i.name = 'pxml_LcXml' AND i.[object_id] = OBJECT_ID('dbo.LcXml')";

        Deploy(json);
        var before = Scalar(nodeTableModified);
        System.Threading.Thread.Sleep(1100);
        Deploy(json);

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT COUNT(*) FROM sys.xml_indexes WHERE name = 'sxml_LcXml' AND secondary_type_desc = 'PATH'"), Is.EqualTo(1));
            Assert.That(before, Is.GreaterThan(0), "the primary XML index has a node table");
            Assert.That(Scalar(nodeTableModified), Is.EqualTo(before), "the second deploy left the secondary index in place");
        });
    }
}
