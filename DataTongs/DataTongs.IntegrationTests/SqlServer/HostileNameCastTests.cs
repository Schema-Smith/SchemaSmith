// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Text.RegularExpressions;
using DataTongs.IntegrationTests.Shared;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace DataTongs.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture("SQL_Latin1_General_CP1_CI_AS")]
[TestFixture("Latin1_General_100_CS_AS")]
public class HostileNameCastTests(string collation) : HostileNameCastSharedTests
{
    private string _database = "";
    private string _serverConnection = "";
    private string _databaseConnection = "";

    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
    protected override string Database => _database;
    protected override string DatabaseConnectionString => _databaseConnection;
    protected override string Schema => "s" + H;
    protected override string H => "a'b%c[d]e.f\\g,h i éΩ";
    protected override bool KeepsTableNamesApart() => collation.Contains("_CS_");
    protected override string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    [OneTimeSetUp]
    public void CreateTheDatabase()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _database = $"DTHostile_{Guid.NewGuid():N}"[..30];
        var props = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _serverConnection = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master", config["SqlServer:User"],
            config["SqlServer:Password"], config["SqlServer:Port"], props);
        _databaseConnection = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], _database, config["SqlServer:User"],
            config["SqlServer:Password"], config["SqlServer:Port"], props);
        using var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_serverConnection);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{_database}] COLLATE {collation}";
        command.ExecuteNonQuery();
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_serverConnection);
        connection.Open();
        using var command = connection.CreateCommand();
        global::Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database);
    }

    // Xml left SelectColumns unread and wrote every column to the file, a column left out on purpose among them.
    [TestCase("[ID], [f], [geo]", "", "<rows><row><c n=\"Id\">1</c><c n=\"f\">1.2345678901234567e+000</c><c n=\"geo\">POINT (1 2 3)</c><c n=\"geo.STSrid\">4326</c></row>"
                                    + "<row><c n=\"Id\">2</c></row><row><c n=\"Id\">3</c></row></rows>", TestName = "XmlHoldsTheSelectedColumnsAlone_EachInItsOwnForm")]
    [TestCase("TOP (1) id, bin", "", "<rows><row><c n=\"Id\">1</c><c n=\"bin\">3q0=</c></row></rows>", TestName = "XmlTakesTheFirstRowsInKeyOrder")]
    [TestCase("DISTINCT grp", "", "<rows><row><c n=\"grp\">7</c></row></rows>", TestName = "XmlTakesADistinctListWithoutTheKey")]
    [TestCase("Id, UPPER(secret) AS secret", "Id > 2", "<rows><row><c n=\"Id\">3</c><c n=\"secret\">C</c></row></rows>", TestName = "XmlTakesAnExpressionAndTheFilter")]
    public void XmlUsesSelectColumns(string select, string filter, string expected)
    {
        // Where the server tells case apart, another spelling is no column of the table.
        if (collation.Contains("_CS_")) select = Regex.Replace(select, @"\bid\b", "Id", RegexOptions.IgnoreCase);
        try
        {
            Exec("CREATE TABLE dbo.picked (Id INT NOT NULL PRIMARY KEY, f FLOAT NULL, geo GEOGRAPHY NULL, bin VARBINARY(5) NULL, grp INT NULL, secret VARCHAR(20) NULL)");
            Exec("INSERT INTO dbo.picked VALUES (3, NULL, NULL, NULL, 7, 'c'), (2, NULL, NULL, NULL, 7, 'b'), (1, 1.2345678901234567, geography::STGeomFromText('POINT (1 2 3)', 4326), 0xDEAD, 7, 'a')");
            var (errors, _) = Cast("Xml", config =>
            {
                config["Tables:0:SelectColumns"] = select;
                config["Tables:0:Filter"] = filter;
                config["ShouldCast:OutputScripts"] = "false";
            }, "dbo.picked");
            Assert.That(errors, Is.Empty);
            Assert.That(Contents(), Is.EqualTo(expected));
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS dbo.picked");
        }
    }

    protected override void CreateSchema(IDbCommand command)
    {
        command.CommandText = $"EXEC(N'CREATE SCHEMA {Quote(Schema).Replace("'", "''")}')";
        command.ExecuteNonQuery();
    }

    protected override void DropSchema(IDbCommand command)
    {
        command.CommandText = $"EXEC(N'DROP SCHEMA {Quote(Schema).Replace("'", "''")}')";
        command.ExecuteNonQuery();
    }
}
