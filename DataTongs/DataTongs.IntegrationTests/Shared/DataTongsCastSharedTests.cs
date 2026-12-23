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
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace DataTongs.IntegrationTests.Shared;

/// <summary>
/// A run driven by its settings, as the CLI drives it, on the MySQL family: a table with a key writes its content file and,
/// when asked, its script; <c>OutputScripts</c> false writes the content file alone; a table with no key to match on is
/// skipped by name and makes the run exit 1.
/// </summary>
[NonParallelizable]
public abstract class DataTongsCastSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }
    protected abstract string Database { get; }
    protected abstract string DatabaseConnectionString { get; }

    private const string Table = "dt_cast_t";
    private IDbConnection _connection = null!;
    private string _outputDir = null!;

    [SetUp]
    public void SetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        _connection.Open();
        _outputDir = Path.Join(Path.GetTempPath(), $"DataTongsCast_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);
        Exec($"DROP TABLE IF EXISTS `{Table}`");
    }

    [TearDown]
    public void TearDown()
    {
        try { Exec($"DROP TABLE IF EXISTS `{Table}`"); }
        finally
        {
            _connection.Dispose();
            if (Directory.Exists(_outputDir)) Directory.Delete(_outputDir, true);
        }
    }

    [Test]
    public void ATableWithAKey_WritesItsContentFile_AndItsScript()
    {
        CreateTable(withKey: true);
        var (exitCode, _) = Cast(outputScripts: true);

        var files = Directory.GetFiles(_outputDir).Select(Path.GetFileName).ToList();
        var writesScripts = WritesScripts();
        Assert.Multiple(() =>
        {
            // Below MySQL 8.0 the script is skipped with a warning and the run reports itself incomplete.
            Assert.That(exitCode, Is.EqualTo(writesScripts ? 0 : 1));
            Assert.That(File.ReadAllText(Path.Join(_outputDir, $"{Table}.tabledata")), Does.Contain("\"Test Item 1\"").And.Contain("\"Test Item 3\""));
            Assert.That(files, writesScripts ? Does.Contain($"Populate {Table}.sql") : Does.Not.Contain($"Populate {Table}.sql"), string.Join(", ", files));
        });
    }

    [Test]
    public void OutputScriptsFalse_WritesTheContentFileAlone()
    {
        CreateTable(withKey: true);
        var (exitCode, _) = Cast(outputScripts: false);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(Directory.GetFiles(_outputDir).Select(Path.GetFileName), Is.EquivalentTo(new[] { $"{Table}.tabledata" }));
        });
    }

    [Test]
    public void ATableWithNoKey_IsSkippedByName_AndTheRunExitsOne()
    {
        CreateTable(withKey: false);
        var (exitCode, errors) = Cast(outputScripts: true);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(Directory.GetFiles(_outputDir), Is.Empty, "nothing is written for a skipped table");
            Assert.That(errors, Has.Some.Contains($"No match columns found for {Table}. Skipping table."));
        });
    }

    // Extraction commands have no time limit by default, so a table another session holds kept the run waiting as long as
    // the server's lock wait, a year unless changed. Source:LockTimeoutSeconds bounds it, and the table's error says so.
    [Test]
    public void ATableAnotherSessionHolds_FailsWithinTheSetting_NamingIt_AndWritesNothingForIt()
    {
        CreateTable(withKey: true);
        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        holder.Open();
        using (var lockIt = holder.CreateCommand()) { lockIt.CommandText = $"LOCK TABLES `{Table}` WRITE"; lockIt.ExecuteNonQuery(); }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        List<string> progressErrors;
        int exitCode;
        try
        {
            (exitCode, _, progressErrors) = CastWith(outputScripts: false, lockTimeoutSeconds: "4");
        }
        finally
        {
            clock.Stop();
            using var unlock = holder.CreateCommand();
            unlock.CommandText = "UNLOCK TABLES";
            unlock.ExecuteNonQuery();
        }

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(progressErrors, Has.Some.Contains($"Error processing table {Table}").And.Contains("Source:LockTimeoutSeconds"), string.Join(" | ", progressErrors));
            // The session is given half the setting on these engines and a table read waits it once (measured: 2.0 s on
            // MySQL, 2.4 s on MariaDB at 4), so the message must not say it waited the setting.
            Assert.That(progressErrors, Has.Some.Contains("DataTongs stopped waiting for it within 4 seconds (Source:LockTimeoutSeconds)")
                                           .And.Not.Contains("waited 4 seconds"), string.Join(" | ", progressErrors));
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "the run waited well past Source:LockTimeoutSeconds (4)");
            Assert.That(Directory.GetFiles(_outputDir), Is.Empty, "a file was written for the held table");
        });
    }

    // A RENAME waiting on another table holds this one: on MySQL 5.7 and MariaDB its catalog rows read short past the lock
    // wait, and the run said the table had no key to match on. It now reports the table as held.
    [Test]
    public void ATableAPendingRenameHolds_IsReportedAsHeld_NotAsHavingNoKey()
    {
        CreateTable(withKey: true);
        Exec($"DROP TABLE IF EXISTS `{Table}_zp`");
        Exec($"CREATE TABLE `{Table}_zp` (`Id` INT NOT NULL PRIMARY KEY)");
        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        holder.Open();
        using (var lockIt = holder.CreateCommand()) { lockIt.CommandText = $"LOCK TABLES `{Table}_zp` WRITE"; lockIt.ExecuteNonQuery(); }
        var renamer = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(DatabaseConnectionString);
        renamer.Open();
        var rename = System.Threading.Tasks.Task.Run(() => { using var c = renamer.CreateCommand(); c.CommandTimeout = 120; c.CommandText = $"RENAME TABLE `{Table}` TO `{Table}_old`, `{Table}_zp` TO `{Table}`"; c.ExecuteNonQuery(); });
        System.Threading.Thread.Sleep(3000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (exitCode, errors, progressErrors) = CastWith(outputScripts: false, lockTimeoutSeconds: "4");
        clock.Stop();
        using (var unlock = holder.CreateCommand()) { unlock.CommandText = "UNLOCK TABLES"; unlock.ExecuteNonQuery(); }
        rename.Wait(TimeSpan.FromSeconds(30));
        renamer.Dispose();
        Exec($"DROP TABLE IF EXISTS `{Table}_old`");
        Exec($"DROP TABLE IF EXISTS `{Table}_zp`");
        var said = errors.Concat(progressErrors).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2), string.Join(" | ", said));
            Assert.That(said, Has.Some.Contains($"Error processing table {Table}").And.Contains("Source:LockTimeoutSeconds"), string.Join(" | ", said));
            Assert.That(said, Has.None.Contains("No match columns").And.None.Contains("does not exist"), "the held table was blamed on the table");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "the run waited well past Source:LockTimeoutSeconds (4)");
            Assert.That(Directory.GetFiles(_outputDir), Is.Empty, "a file was written for the held table");
        });
    }

    private bool WritesScripts()
    {
        using var probe = _connection.CreateCommand();
        return !(Platform == Platform.MySQL && TargetVersionDetector.Detect(probe, Platform, Database).ServerComparable is > 0 and < 800);
    }

    private void CreateTable(bool withKey)
    {
        Exec($"CREATE TABLE `{Table}` (`Id` INT NOT NULL{(withKey ? " PRIMARY KEY" : "")}, `Name` VARCHAR(100) NOT NULL, `Description` VARCHAR(500) NULL)");
        Exec($"INSERT INTO `{Table}` (`Id`, `Name`, `Description`) VALUES (1, 'Test Item 1', 'one'), (2, 'Test Item 2', NULL), (3, 'Test Item 3', 'three')");
    }

    // XML cannot hold a control character, so an Xml cast stops the table, naming the column and the character, and says that
    // Json carries it; nothing is written for the table.
    [Test]
    public void AnXmlCastOfAControlCharacter_StopsTheTable_NamingTheColumnAndCharacter()
    {
        Exec($"CREATE TABLE `{Table}` (`Id` INT NOT NULL PRIMARY KEY, `Note` VARCHAR(50) NULL)");
        Exec($"INSERT INTO `{Table}` VALUES (1, 'plain'), (2, CONCAT('a', CHAR(1), 'b'))");

        var (exitCode, _, progressErrors) = CastWith(outputScripts: true, lockTimeoutSeconds: null, encoding: "Xml");

        var written = Directory.GetFiles(_outputDir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(progressErrors, Has.Count.EqualTo(1), string.Join(" | ", progressErrors));
            Assert.That(progressErrors.FirstOrDefault(), Does.Contain(Table).And.Contain("column `Note`").And.Contain("0x0001")
                .And.Contain("XML cannot hold").And.Contain("Json"), string.Join(" | ", progressErrors));
            Assert.That(written, Is.Empty, "nothing is written for the table");
        });
    }

    [TestCase("Json")]
    [TestCase("Xml")]
    public void AColumnNamedAsASpatialColumnsSrid_StopsTheTable_NamingBoth(string encoding)
    {
        Exec($"CREATE TABLE `{Table}` (id INT PRIMARY KEY, shape GEOMETRY NULL, `shape.STSrid` INT NULL)");
        Exec($"INSERT INTO `{Table}` VALUES (1, ST_GeomFromText('POINT(1 2)', 4326), 3857)");

        var (exitCode, _, progressErrors) = CastWith(outputScripts: true, lockTimeoutSeconds: null, encoding: encoding);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(progressErrors, Has.Count.EqualTo(1).And.Some.Contains(Table).And.Some.Contains("'shape.STSrid'").And.Some.Contains("Rename the column"), string.Join(" | ", progressErrors));
            Assert.That(Directory.GetFiles(_outputDir), Is.Empty, "nothing is written for the table");
        });
    }

    private (int ExitCode, List<string> Errors) Cast(bool outputScripts)
    {
        var (exitCode, errors, _) = CastWith(outputScripts, lockTimeoutSeconds: null);
        return (exitCode, errors);
    }

    private (int ExitCode, List<string> Errors, List<string> ProgressErrors) CastWith(bool outputScripts, string lockTimeoutSeconds,
        string encoding = null)
    {
        var errors = new List<string>();
        var progressErrors = new List<string>();
        var errorLog = Substitute.For<ILog>();
        errorLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var progressLog = Substitute.For<ILog>();
        progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => progressErrors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            LogFactory.Register("ErrorLog", errorLog);
            LogFactory.Register("ProgressLog", progressLog);
            ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            using var scope = IsolatedConfigScope.Create();
            var config = scope.Config;
            config["Source:Server"] = config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1";
            config["Source:Port"] = config[$"{ConfigPrefix}:Port"];
            config["Source:User"] = config[$"{ConfigPrefix}:User"];
            config["Source:Password"] = config[$"{ConfigPrefix}:Password"];
            config["Source:Database"] = Database;
            foreach (var prop in global::Schema.DataAccess.ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"))
                config[$"Source:ConnectionProperties:{prop.Key}"] = prop.Value;
            config["Tables:0:Name"] = Table;
            config["ShouldCast:OutputContentFiles"] = "true";
            config["ShouldCast:OutputScripts"] = outputScripts ? "true" : "false";
            config["ShouldCast:TokenizeScripts"] = "false";
            config["ContentPath"] = _outputDir;
            config["ScriptPath"] = _outputDir;
            config["Source:LockTimeoutSeconds"] = lockTimeoutSeconds;
            if (encoding != null) config["ShouldCast:DeliveryEncoding"] = encoding;
            try
            {
                var tongs = new global::DataTongs.DataTongs(Platform);
                tongs.CastData();
                return (tongs.ExitCode, errors, progressErrors);
            }
            finally
            {
                LogFactory.Clear();
            }
        }
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
