// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Text.RegularExpressions;
using log4net;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;
using Schema.IntegrationTests.Shared;

namespace DataTongs.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
public class DataTongsTests
{
    private string _integrationDb = "";
    private string _connectionString;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test",null);
        var connProps = ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, config["PostgreSQL:Server"], "postgres", config["PostgreSQL:User"], config["PostgreSQL:Password"], config["PostgreSQL:Port"], connProps);
        _integrationDb = GenerateUniqueDBName("DataTongs");

        CreateTestDatabases();
    }

    // XML cannot hold a control character, so an Xml cast stops the table, naming the column and the character, and says that
    // Json carries it; nothing is written for the table.
    [Test]
    [NonParallelizable]
    public void AnXmlCastOfAControlCharacter_StopsTheTable_NamingTheColumnAndCharacter()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""XmlControl"";
CREATE TABLE public.""XmlControl"" (""Id"" INT NOT NULL PRIMARY KEY, ""Note"" VARCHAR(50) NULL);
INSERT INTO public.""XmlControl"" VALUES (1, 'plain'), (2, 'a' || chr(1) || 'b');";
        cmd.ExecuteNonQuery();

        var progressErrors = new System.Collections.Generic.List<string>();
        var progressLog = Substitute.For<ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => progressErrors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var file = Substitute.For<IFile>();
        try
        {
            lock (FactoryContainer.SharedLockObject)
            {
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", progressLog);
                FactoryContainer.Register(Substitute.For<IEnvironment>());
                FactoryContainer.Register(file);
                FactoryContainer.Register(Substitute.For<IDirectory>());
                try
                {
                    var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
                    config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
                    config["Source:Port"] = config["PostgreSQL:Port"];
                    config["Source:User"] = config["PostgreSQL:User"];
                    config["Source:Password"] = config["PostgreSQL:Password"];
                    config["Source:database"] = _integrationDb;
                    foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                        config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
                    config["Tables:0:Name"] = "public.XmlControl";
                    config["ShouldCast:OutputScripts"] = "true";
                    config["ShouldCast:DeliveryEncoding"] = "Xml";

                    var tongs = new DataTongs(Platform.PostgreSQL);
                    tongs.CastData();

                    Assert.Multiple(() =>
                    {
                        Assert.That(tongs.ExitCode, Is.EqualTo(2));
                        Assert.That(progressErrors, Has.Count.EqualTo(1), string.Join(" | ", progressErrors));
                        Assert.That(progressErrors.Count > 0 ? progressErrors[0] : "", Does.Contain("XmlControl").And.Contain("column \"Note\"")
                            .And.Contain("0x0001").And.Contain("XML cannot hold").And.Contain("Json"), string.Join(" | ", progressErrors));
                        file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
                    });
                }
                finally
                {
                    ClearRegistrations();
                }
            }
        }
        finally
        {
            cmd.CommandText = @"DROP TABLE IF EXISTS public.""XmlControl""";
            cmd.ExecuteNonQuery();
        }

        static void ClearRegistrations()
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    // PostgreSQL folds an unquoted alias to lower case, so the file named the column "name"; the script then stored NULL in "Name".
    // A JSON value is written to Xml as JSON text only where its key is known as the column's, or the string "1" becomes the number 1.
    [TestCase("Json", "\"Name\":\"A\",\"Doc\":\"1\"", "\"name\"")]
    [TestCase("Xml", "<c n=\"Name\">A</c><c n=\"Doc\">\"1\"</c>", "n=\"name\"")]
    [NonParallelizable]
    public void ASelectColumnsAliasInAnotherCase_IsWrittenAsItsColumnIsSpelled(string encoding, string written, string misspelled)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DROP TABLE IF EXISTS public.\"AliasCase\"; CREATE TABLE public.\"AliasCase\" (\"Id\" INT NOT NULL PRIMARY KEY, \"Name\" VARCHAR(50) NULL, \"Doc\" JSONB NULL); " +
                          "INSERT INTO public.\"AliasCase\" VALUES (1, 'a', '\"1\"')";
        cmd.ExecuteNonQuery();
        var content = "";
        var file = Substitute.For<IFile>();
        file.When(f => f.WriteAllText(Arg.Is<string>(p => p.EndsWith(".tabledata")), Arg.Any<string>())).Do(ci => content = ci.ArgAt<string>(1));
        try
        {
            lock (FactoryContainer.SharedLockObject)
            {
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", Substitute.For<ILog>());
                FactoryContainer.Register(Substitute.For<IEnvironment>());
                FactoryContainer.Register(file);
                FactoryContainer.Register(Substitute.For<IDirectory>());
                try
                {
                    var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
                    config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
                    config["Source:Port"] = config["PostgreSQL:Port"];
                    config["Source:User"] = config["PostgreSQL:User"];
                    config["Source:Password"] = config["PostgreSQL:Password"];
                    config["Source:database"] = _integrationDb;
                    foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                        config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
                    config["Tables:0:Name"] = "public.AliasCase";
                    config["Tables:0:SelectColumns"] = "\"Id\", upper(\"Name\") AS Name, \"Doc\" AS Doc";
                    config["ShouldCast:DeliveryEncoding"] = encoding;

                    new DataTongs(Platform.PostgreSQL).CastData();
                }
                finally
                {
                    FactoryContainer.Clear();
                    LogFactory.Clear();
                }
            }
        }
        finally
        {
            cmd.CommandText = "DROP TABLE IF EXISTS public.\"AliasCase\"";
            cmd.ExecuteNonQuery();
        }

        Assert.That(content, Does.Contain(written).And.Not.Contain(misspelled));
    }

    [TestCase("Json")]
    [TestCase("Xml")]
    public void AColumnNamedAsASpatialColumnsSrid_StopsTheTable_NamingBoth(string encoding)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pg_available_extensions WHERE name = 'postgis'";
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) Assert.Ignore("PostGIS is not available on this server.");
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""SridClash"";
CREATE EXTENSION IF NOT EXISTS postgis;
CREATE TABLE public.""SridClash"" (""Id"" INT NOT NULL PRIMARY KEY, ""Shape"" geometry NULL, ""Shape.STSrid"" INT NULL);
INSERT INTO public.""SridClash"" VALUES (1, ST_GeomFromText('POINT(1 2)', 4326), 3857);";
        cmd.ExecuteNonQuery();

        var progressErrors = new System.Collections.Generic.List<string>();
        var progressLog = Substitute.For<ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => progressErrors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var file = Substitute.For<IFile>();
        try
        {
            lock (FactoryContainer.SharedLockObject)
            {
                LogFactory.Register("ErrorLog", Substitute.For<ILog>());
                LogFactory.Register("ProgressLog", progressLog);
                FactoryContainer.Register(Substitute.For<IEnvironment>());
                FactoryContainer.Register(file);
                FactoryContainer.Register(Substitute.For<IDirectory>());
                try
                {
                    var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
                    config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
                    config["Source:Port"] = config["PostgreSQL:Port"];
                    config["Source:User"] = config["PostgreSQL:User"];
                    config["Source:Password"] = config["PostgreSQL:Password"];
                    config["Source:database"] = _integrationDb;
                    foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                        config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
                    config["Tables:0:Name"] = "public.SridClash";
                    config["ShouldCast:OutputScripts"] = "true";
                    config["ShouldCast:DeliveryEncoding"] = encoding;

                    var tongs = new DataTongs(Platform.PostgreSQL);
                    tongs.CastData();

                    Assert.Multiple(() =>
                    {
                        Assert.That(tongs.ExitCode, Is.EqualTo(2));
                        Assert.That(progressErrors, Has.Count.EqualTo(1), string.Join(" | ", progressErrors));
                        Assert.That(progressErrors, Has.Some.Contains("SridClash").And.Some.Contains("'Shape.STSrid'").And.Some.Contains("Rename the column"), string.Join(" | ", progressErrors));
                        file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
                    });
                }
                finally
                {
                    ClearRegistrations();
                }
            }
        }
        finally
        {
            cmd.CommandText = @"DROP TABLE IF EXISTS public.""SridClash""";
            cmd.ExecuteNonQuery();
        }

        static void ClearRegistrations()
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    [Test]
    [NonParallelizable]
    public void SchouldTongTableData()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""TestTable"";
CREATE TABLE public.""TestTable"" (
  ""Id"" INT NOT NULL PRIMARY KEY,
  ""Name"" VARCHAR(100) NOT NULL,
  ""Description"" VARCHAR(500) NULL,
  ""CreatedDate"" DATE NOT NULL DEFAULT CURRENT_DATE
);

INSERT INTO public.""TestTable"" (""Id"", ""Name"", ""Description"") 
  VALUES (1, 'Test Item 1', 'This is a test item.'),
         (2, 'Test Item 2', 'This is another test item.'),
         (3, 'Test Item 3', 'This is yet another test item.');
";
        cmd.ExecuteNonQuery();

        var errorLog = Substitute.For<ILog>();
        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var file = Substitute.For<IFile>();
        var directory = Substitute.For<IDirectory>();
        lock (FactoryContainer.SharedLockObject)
        {
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);
            FactoryContainer.Register(environment);
            FactoryContainer.Register(file);
            FactoryContainer.Register(directory);


            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config["PostgreSQL:Port"];
            config["Source:User"] = config["PostgreSQL:User"];
            config["Source:Password"] = config["PostgreSQL:Password"];
            config["Source:database"] = _integrationDb;
            foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            config["Tables:0:Name"] = "public.TestTable";
            config["ShouldCast:OutputScripts"] = "true";

            var tongs = new DataTongs(Platform.PostgreSQL);
            tongs.CastData();

            file.Received(2).WriteAllText(Arg.Any<string>(), Arg.Any<string>());
            file.Received(1).WriteAllText(Arg.Is<string>(s => s.EndsWithIgnoringCase("public.TestTable.tabledata")), Arg.Is<string>(s => s.ContainsIgnoringCase("\"Description\":\"This is a test item.\",\"Id\":1,\"Name\":\"Test Item 1\"}")));
            // Outside a template nothing can declare a content token, so the script holds the rows, and before them the columns their keys name.
            file.Received(1).WriteAllText(Arg.Is<string>(s => s.EndsWithIgnoringCase("Populate public.TestTable.sql")),
                Arg.Is<string>(s => Regex.IsMatch(s, @"v_json JSON = /\*ss-content-keys:[A-Za-z0-9+/=]+\*/'\[\{") && s.Contains("\"Name\":\"Test Item 3\"}]';") && !s.Contains("{{")));
            errorLog.DidNotReceive().Error(Arg.Any<string>());
            progressLog.DidNotReceive().Error(Arg.Is<string>(s => s.ContainsIgnoringCase("No match columns found")));

            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    [Test]
    [NonParallelizable]
    public void SchouldLogWhenUnableToDetectKeyColumns()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""TestTable"";
CREATE TABLE public.""TestTable"" (
  ""Id"" INT NOT NULL, -- No primary key defined
  ""Name"" VARCHAR(100) NOT NULL,
  ""Description"" VARCHAR(500) NULL,
  ""CreatedDate"" DATE NOT NULL DEFAULT CURRENT_DATE
);

INSERT INTO public.""TestTable"" (""Id"", ""Name"", ""Description"") 
  VALUES (1, 'Test Item 1', 'This is a test item.'),
         (2, 'Test Item 2', 'This is another test item.'),
         (3, 'Test Item 3', 'This is yet another test item.');
";
        cmd.ExecuteNonQuery();

        var errorLog = Substitute.For<ILog>();
        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var file = Substitute.For<IFile>();
        var directory = Substitute.For<IDirectory>();
        lock (FactoryContainer.SharedLockObject)
        {
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);
            FactoryContainer.Register(environment);
            FactoryContainer.Register(file);
            FactoryContainer.Register(directory);

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config["PostgreSQL:Port"];
            config["Source:User"] = config["PostgreSQL:User"];
            config["Source:Password"] = config["PostgreSQL:Password"];
            config["Source:database"] = _integrationDb;
            foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            config["Tables:0:Name"] = "public.TestTable";
            config["ShouldCast:OutputScripts"] = "true";

            var tongs = new DataTongs(Platform.PostgreSQL);
            tongs.CastData();

            file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
            // A skipped table is reported in the error log too, and the run reports itself incomplete.
            errorLog.Received(1).Error(Arg.Is<string>(s => s.ContainsIgnoringCase("No match columns found for public.TestTable. Skipping table.")));
            progressLog.Received(1).Error(Arg.Is<string>(s => s.ContainsIgnoringCase("  No match columns found for public.TestTable. Skipping table.")));
            Assert.That(tongs.ExitCode, Is.EqualTo(1));

            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    [Test]
    [NonParallelizable]
    public void SchouldTongTableDataWithoutScript()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_integrationDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""TestTable"";
CREATE TABLE public.""TestTable"" (
  ""Id"" INT NOT NULL PRIMARY KEY,
  ""Name"" VARCHAR(100) NOT NULL,
  ""Description"" VARCHAR(500) NULL,
  ""CreatedDate"" DATE NOT NULL DEFAULT CURRENT_DATE
);

INSERT INTO public.""TestTable"" (""Id"", ""Name"", ""Description"") 
  VALUES (1, 'Test Item 1', 'This is a test item.'),
         (2, 'Test Item 2', 'This is another test item.'),
         (3, 'Test Item 3', 'This is yet another test item.');
";
        cmd.ExecuteNonQuery();

        var errorLog = Substitute.For<ILog>();
        var progressLog = Substitute.For<ILog>();
        var environment = Substitute.For<IEnvironment>();
        var file = Substitute.For<IFile>();
        var directory = Substitute.For<IDirectory>();
        lock (FactoryContainer.SharedLockObject)
        {
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);
            FactoryContainer.Register(environment);
            FactoryContainer.Register(file);
            FactoryContainer.Register(directory);


            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            config["Source:Server"] = config["PostgreSQL:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config["PostgreSQL:Port"];
            config["Source:User"] = config["PostgreSQL:User"];
            config["Source:Password"] = config["PostgreSQL:Password"];
            config["Source:database"] = _integrationDb;
            foreach (var prop in ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            config["Tables:0:Name"] = "public.TestTable";
            config["ShouldCast:OutputScripts"] = "false";

            var tongs = new DataTongs(Platform.PostgreSQL);
            tongs.CastData();

            file.Received(1).WriteAllText(Arg.Any<string>(), Arg.Any<string>());
            file.Received(1).WriteAllText(Arg.Is<string>(s => s.EndsWithIgnoringCase("public.TestTable.tabledata")), Arg.Is<string>(s => s.ContainsIgnoringCase("\"Description\":\"This is a test item.\",\"Id\":1,\"Name\":\"Test Item 1\"}")));
            errorLog.DidNotReceive().Error(Arg.Any<string>());
            progressLog.DidNotReceive().Error(Arg.Is<string>(s => s.ContainsIgnoringCase("No match columns found")));

            FactoryContainer.Clear();
            LogFactory.Clear();
        }
    }

    [OneTimeTearDown]
    public void RunAfterAnyTests()
    {
        DropTestDatabases();
    }
    
    private static string GenerateUniqueDBName(string dbName)
    {
        dbName = dbName ?? throw new ArgumentNullException(nameof(dbName));
        var uniqueSegment = Guid.NewGuid().ToString().Replace(" - ", "_").Substring(0, 8);
        return $"{dbName}_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{uniqueSegment}";
    }

    private void CreateTestDatabases()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = @$"CREATE DATABASE ""{_integrationDb}"";";
        cmd.ExecuteNonQuery();

        conn.Close();
    }

    private void DropTestDatabases()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        DropOneDatabase(cmd, _integrationDb);

        conn.Close();
    }

    private static void DropOneDatabase(IDbCommand cmd, string dbName)
    {
        cmd.CommandText = @$"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid();";
        cmd.ExecuteNonQuery();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = @$"DROP DATABASE IF EXISTS ""{dbName}"";";
        cmd.ExecuteNonQuery();
    }
}
