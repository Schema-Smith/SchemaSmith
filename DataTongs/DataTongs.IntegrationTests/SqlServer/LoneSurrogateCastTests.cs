// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using DataTongs.IntegrationTests.Support;
using log4net;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace DataTongs.IntegrationTests.SqlServer;

/// <summary>
/// nvarchar holds UTF-16 code units, so a lone half of a surrogate pair is a value SQL Server stores and returns, and no other
/// engine can store one. A run driven by its settings writes the content file and script, and the script puts every value
/// back code unit for code unit.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class LoneSurrogateCastTests
{
    private const string Table = "dt_lone_surrogate";
    private string _database = "";
    private string _serverConnection = "";
    private IDbConnection _connection = null!;
    private string _outputDir = null!;

    [OneTimeSetUp]
    public void CreateTheDatabase()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _database = $"DTSurrogate_{Guid.NewGuid():N}"[..30];
        var props = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _serverConnection = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master", config["SqlServer:User"],
            config["SqlServer:Password"], config["SqlServer:Port"], props);
        using var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_serverConnection);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{_database}]";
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

    [SetUp]
    public void CreateTheTable()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_serverConnection);
        _connection.Open();
        _connection.ChangeDatabase(_database);
        _outputDir = Path.Join(Path.GetTempPath(), $"DataTongsSurrogate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);
        Exec($@"
CREATE TABLE [dbo].[{Table}] ([Id] INT NOT NULL PRIMARY KEY, [S] NVARCHAR(50) NULL);
INSERT INTO [dbo].[{Table}] VALUES
    (1, N'a' + NCHAR(0xD83D) + N'b'),
    (2, N'a' + NCHAR(0xDE00) + N'b'),
    (3, N'a' + NCHAR(0xD83D) + NCHAR(0xDE00) + N'b'),
    (4, NCHAR(0xDE00) + NCHAR(0xD83D)),
    (5, N'a' + NCHAR(1) + N'b');");
    }

    [TearDown]
    public void DropTheTable()
    {
        try { Exec($"DROP TABLE IF EXISTS [dbo].[{Table}]"); }
        finally
        {
            _connection.Dispose();
            if (Directory.Exists(_outputDir)) Directory.Delete(_outputDir, true);
        }
    }

    [Test]
    public void AJsonCast_WritesTheTable_AndItsScriptPutsEachValueBackExactly()
    {
        var before = Values();
        var (exitCode, errors) = Cast("Json");

        var scripts = Directory.GetFiles(_outputDir, "*.sql");
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty, "the cast reported errors");
            Assert.That(exitCode, Is.Zero);
            Assert.That(scripts, Has.Length.EqualTo(1), "one script; the run wrote: " + string.Join(", ", Directory.GetFiles(_outputDir).Select(Path.GetFileName)));
        });

        Exec($"UPDATE [dbo].[{Table}] SET [S] = N'changed'");
        Exec(File.ReadAllText(scripts[0]));

        Assert.That(Values(), Is.EqualTo(before), "each value as it was extracted (UTF-16LE hex)");
    }

    // XML cannot hold the character at all, so the table stops, saying which column and what carries it.
    [Test]
    public void AnXmlCast_StopsTheTable_NamingTheColumn_AndWhatCarriesIt()
    {
        var (exitCode, errors) = Cast("Xml");

        var written = Directory.GetFiles(_outputDir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.Not.Zero);
            Assert.That(errors, Has.Count.EqualTo(1), string.Join(" | ", errors));
            Assert.That(errors.FirstOrDefault(), Does.Contain(Table).And.Contain("[S]").And.Contain("0xD83D")
                .And.Contain("XML cannot hold").And.Contain("Json"), string.Join(" | ", errors));
            Assert.That(errors.FirstOrDefault(), Does.Not.Contain("BINARY BASE64"), "SQL Server's own advice does not apply to a delivery file");
            Assert.That(written, Is.Empty, "nothing is written for the table");
        });
    }

    [TestCase("Json")]
    [TestCase("Xml")]
    public void AColumnNamedAsASpatialColumnsSrid_StopsTheTable_NamingBoth(string encoding)
    {
        Exec($"DROP TABLE [dbo].[{Table}]");
        Exec($"CREATE TABLE [dbo].[{Table}] ([Id] INT NOT NULL PRIMARY KEY, [Shape] GEOMETRY NULL, [Shape.STSrid] INT NULL)");
        Exec($"INSERT INTO [dbo].[{Table}] VALUES (1, geometry::STGeomFromText('POINT(1 2)', 4326), 3857)");

        var (exitCode, errors) = Cast(encoding);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(errors, Has.Count.EqualTo(1).And.Some.Contains(Table).And.Some.Contains("'Shape.STSrid'").And.Some.Contains("Rename the column"), string.Join(" | ", errors));
            Assert.That(Directory.GetFiles(_outputDir, "*", SearchOption.AllDirectories), Is.Empty, "nothing is written for the table");
        });
    }

    private (int ExitCode, List<string> Errors) Cast(string encoding)
    {
        var errors = new List<string>();
        var errorLog = Substitute.For<ILog>();
        errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        errorLog.When(l => l.Error(Arg.Any<object>(), Arg.Any<Exception>())).Do(ci => errors.Add($"{ci.ArgAt<object>(0)} {ci.ArgAt<Exception>(1)?.Message}"));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Unregister<IMergeScriptHelper>();
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            using var scope = IsolatedConfigScope.Create();
            var config = scope.Config;
            config["Source:Server"] = config["SqlServer:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config["SqlServer:Port"];
            config["Source:User"] = config["SqlServer:User"];
            config["Source:Password"] = config["SqlServer:Password"];
            config["Source:Database"] = _database;
            foreach (var prop in ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            config["Tables:0:Name"] = $"dbo.{Table}";
            config["ShouldCast:OutputContentFiles"] = "true";
            config["ShouldCast:OutputScripts"] = "true";
            config["ShouldCast:TokenizeScripts"] = "false";
            config["ShouldCast:MergeUpdate"] = "true";
            config["ShouldCast:MergeDelete"] = "true";
            config["ShouldCast:DeliveryEncoding"] = encoding;
            config["ContentPath"] = _outputDir;
            config["ScriptPath"] = _outputDir;
            try
            {
                var tongs = new global::DataTongs.DataTongs(Platform.SqlServer);
                tongs.CastData();
                return (tongs.ExitCode, errors);
            }
            finally
            {
                LogFactory.Clear();
            }
        }
    }

    private string Values()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT [Id], CONVERT(VARCHAR(200), CAST([S] AS VARBINARY(200)), 2) FROM [dbo].[{Table}] ORDER BY [Id]";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add($"{reader.GetValue(0)}:{reader.GetValue(1)}");
        return string.Join("|", rows);
    }

    private void Exec(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
