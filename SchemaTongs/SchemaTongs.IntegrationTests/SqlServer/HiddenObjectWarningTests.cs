// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// SQL Server shows a login only the objects it holds a permission on, so a first extraction by a login that could not see
/// a table, view, trigger or module left it out without a word, with exit 0. A login that does not see every object is now
/// told so, and the run exits 1; one that sees everything (a db_owner member, VIEW DEFINITION on the database) is not.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class HiddenObjectWarningTests
{
    private const string Login = "ss_hidden_login";
    private readonly string _password = "Hw!" + Guid.NewGuid().ToString("N")[..20];
    private string _db = "", _productPath = "";
    private IConfigurationRoot _config = null!;

    private string Connection(string database, string user = null, string password = null) =>
        ConnectionString.Build(Platform.SqlServer, _config["SqlServer:Server"], database, user ?? _config["SqlServer:User"],
            password ?? _config["SqlServer:Password"], _config["SqlServer:Port"], ConnectionString.ReadProperties(_config, "SqlServer:ConnectionProperties"));

    private void Run(string database, string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(Connection(database));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void DropLogin()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Run("master", $"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
    }

    [SetUp]
    public void ADatabaseWithAHiddenTable()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_hw_{Guid.NewGuid():N}"[..22];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsHiddenSs_{Guid.NewGuid():N}");
        DropLogin();
        Run("master", $"CREATE DATABASE [{_db}]");
        Run(_db, "CREATE TABLE dbo.seen (id INT NOT NULL PRIMARY KEY); CREATE TABLE dbo.hidden (id INT NOT NULL PRIMARY KEY);");
        // The helpers, installed by the test login, so the restricted login only reads.
        Extract();
        Run("master", $"CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF");
        Run(_db, $"CREATE USER [{Login}] FOR LOGIN [{Login}]; GRANT SELECT ON dbo.seen TO [{Login}]; GRANT EXECUTE, SELECT ON SCHEMA::SchemaSmith TO [{Login}];");
    }

    [TearDown]
    public void DropIt()
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Run("master", $"IF DB_ID(N'{_db}') IS NOT NULL BEGIN ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]; END");
        DropLogin();
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private (List<string> Warnings, int ExitCode) Extract(string user = null, string password = null)
    {
        var warnings = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config["SqlServer:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config["SqlServer:Port"],
                ["Source:User"] = user ?? _config["SqlServer:User"],
                ["Source:Password"] = password ?? _config["SqlServer:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "HiddenProduct",
                ["Template:Name"] = "Main",
                [SettingsKeys.ShouldCast.ValidateScripts] = "false",
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, "SqlServer:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            var tongs = new global::SchemaTongs.SchemaTongs(Platform.SqlServer);
            tongs.CastTemplate();
            return (warnings, tongs.ExitCode);
        }
    }

    private static IEnumerable<string> Hidden(List<string> warnings) => warnings.Where(w => w.Contains("cannot see every object", StringComparison.Ordinal));

    [Test]
    public void AFirstExtractionByALoginThatCannotSeeEveryObject_IsWarned_AndExitsOne()
    {
        Directory.Delete(_productPath, true);

        var (warnings, exitCode) = Extract(Login, _password);

        Assert.Multiple(() =>
        {
            Assert.That(Hidden(warnings), Has.Some.Contains("Grant this login VIEW DEFINITION on the database"), "warnings: " + string.Join(" | ", warnings));
            Assert.That(exitCode, Is.EqualTo(1), "objects that may be missing make the run exit 1");
        });
    }

    [TestCase("ALTER ROLE db_owner ADD MEMBER [{0}]")]
    [TestCase("GRANT VIEW DEFINITION TO [{0}]")]
    public void ALoginThatSeesEveryObject_IsNotWarned(string grant)
    {
        Run(_db, string.Format(System.Globalization.CultureInfo.InvariantCulture, grant, Login) + $"; GRANT SELECT ON dbo.hidden TO [{Login}]");
        Directory.Delete(_productPath, true);

        var (warnings, exitCode) = Extract(Login, _password);

        Assert.Multiple(() =>
        {
            Assert.That(Hidden(warnings), Is.Empty);
            Assert.That(exitCode, Is.Zero, "warnings: " + string.Join(" | ", warnings));
        });
    }
}
