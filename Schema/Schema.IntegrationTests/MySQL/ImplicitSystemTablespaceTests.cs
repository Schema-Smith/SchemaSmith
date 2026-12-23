// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;

namespace Schema.IntegrationTests.MySQL;

/// <summary>
/// With innodb_file_per_table OFF every new table lands in the system tablespace without asking for it, and space 0
/// alone cannot tell that from an explicit placement. Reading it as innodb_system wrote that placement into every
/// extracted table, which a deploy elsewhere then pinned into the shared system tablespace. The variable is global only,
/// so this is apart from TablespaceQuenchTests: a table any other test creates meanwhile stays in the system tablespace.
/// </summary>
[Category("MySQL")]
[Category("Integration")]
[Category("ServerGlobal")]
[TestFixture]
[NonParallelizable]
public class ImplicitSystemTablespaceTests
{
    private const string TableName = "ts_implicit_system";
    private IDbConnection _connection = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.MySQL).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _connection?.Dispose();

    [Test]
    public void ATableInTheSystemTablespaceOnlyByDefault_ExtractsWithNoPlacement()
    {
        using var alone = ServerGlobalGuard.Exclusive(Platform.MySQL, FixtureSetup.GetMainDbConnectionString(), "innodb_file_per_table");
        var original = Scalar("SELECT @@GLOBAL.innodb_file_per_table");
        try
        {
            Exec("SET GLOBAL innodb_file_per_table = 0");
            Exec($"CALL SchemaSmith_TableQuench('TablespaceProduct', '{FixtureSetup.MainDb}', '" + $$"""
                [{ "Name": "`{{TableName}}`", "Engine": "InnoDB",
                   "Columns": [ { "Name": "`id`", "DataType": "INT", "Nullable": false } ],
                   "Indexes": [ { "Name": "`pk_{{TableName}}`", "PrimaryKey": true, "Unique": true, "IndexColumns": "`id`" } ] }]
                """ + "', 0, 0, 0)");
            var extracted = Scalar($"CALL SchemaSmith_GenerateTableJSON('{FixtureSetup.MainDb}', '{TableName}')");
            Assert.That(extracted, Does.Contain(TableName).And.Not.Contain("innodb_system"));
        }
        finally
        {
            Exec($"SET GLOBAL innodb_file_per_table = {(original is "1" or "ON" ? 1 : 0)}");
            Exec($"DROP TABLE IF EXISTS `{FixtureSetup.MainDb}`.`{TableName}`");
        }
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private string Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        return cmd.ExecuteScalar()?.ToString();
    }
}
