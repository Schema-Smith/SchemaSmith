// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// How a failed product-level script (Product.json ScriptFolders, run in the server's own database) is reported, through a
/// whole SchemaQuench run. The package is the ProductScriptArtifactProbe test product, whose one template is a no-op, with
/// its Before script replaced.
/// </summary>
[Category("Integration")]
[NonParallelizable]
public abstract class ProductScriptFailureSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ProductPlatformFolder { get; }
    protected abstract IConfigurationRoot Config { get; }
    /// <summary>A connection to the server, for reading and cleaning up what a script did.</summary>
    protected abstract string AdminConnectionString { get; }
    protected abstract string MainDb { get; }

    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    private string _package = null!;
    private int? _exitCode;

    [SetUp]
    public void CopyTheProbeProduct()
    {
        _package = Path.Join(Path.GetTempPath(), $"SchemaQuench_ProductScript_{Guid.NewGuid():N}");
        CopyDirectory(TestHelper.GetTestProductPath(ProductPlatformFolder, "ProductScriptArtifactProbe"), _package);
        foreach (var file in Directory.GetFiles(Path.Join(_package, "Before"))) File.Delete(file);
    }

    [TearDown]
    public void DeleteTheCopy()
    {
        if (Directory.Exists(_package)) Directory.Delete(_package, true);
    }

    // MySQL and MariaDB end a SLEEP the client killed at Target:CommandTimeoutSeconds as if it had finished, and the driver's
    // KILL QUERY let the script's later statements run: a product script stopped at the limit read as quenched (2.8.0: exit 0,
    // the later statement ran). On SQL Server and PostgreSQL the driver's timeout stopped it, but the run named no setting.
    [Test]
    public void AProductScriptStoppedAtTheLimit_IsReportedAsACommandTimeout_AndItsLaterStatementsDoNotRun()
    {
        var marker = $"qk_{Guid.NewGuid():N}"[..16];
        var (sleep, later, exists, drop) = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ("WAITFOR DELAY '00:00:20';", $"CREATE TABLE [{MainDb}].dbo.{marker} (id INT);",
                $"SELECT COUNT(*) FROM [{MainDb}].sys.tables WHERE name = '{marker}'", $"DROP TABLE IF EXISTS [{MainDb}].dbo.{marker}"),
            Platform.PostgreSQL => ("SELECT pg_sleep(20);", $"CREATE ROLE {marker};",
                $"SELECT COUNT(*) FROM pg_roles WHERE rolname = '{marker}'", $"DROP ROLE IF EXISTS {marker}"),
            _ => ("DO SLEEP(20);", $"CREATE TABLE `{MainDb}`.{marker} (id INT);",
                $"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{marker}'", $"DROP TABLE IF EXISTS `{MainDb}`.{marker}"),
        };
        File.WriteAllText(Path.Join(_package, "Before", "04_nightly.sql"), $"{sleep}\n{later}");
        try
        {
            var log = Run(new Dictionary<string, string> { ["Target:CommandTimeoutSeconds"] = "8" });
            var created = AdminScalar(exists);
            var failure = log.FirstOrDefault(l => l.Contains("Unable to quench") && l.Contains("04_nightly"));
            Assert.Multiple(() =>
            {
                Assert.That(_exitCode, Is.EqualTo(2), "the run did not fail: " + string.Join(" | ", log));
                Assert.That(failure, Is.Not.Null, "no failure line names the stopped script: " + string.Join(" | ", log));
                Assert.That(failure ?? "", Does.Contain("Target:CommandTimeoutSeconds"), "the failure names the setting that stopped it");
                Assert.That(created, Is.EqualTo(0), "the statement after the stopped one ran");
            });
        }
        finally
        {
            AdminExec(drop);
        }
    }

    // A failed product script went to the progress log (and the console) as the exception's ToString(): its type and a
    // stack trace. A template script reports the message; the stack belongs in the error log.
    [Test]
    public void AFailedProductScript_IsReportedByItsMessage_WithTheStackTraceInTheErrorLogOnly()
    {
        File.WriteAllText(Path.Join(_package, "Before", "05_broken.sql"), "SELECT * FROM no_such_table_for_this_test;");

        var log = Run(new Dictionary<string, string>());

        var failure = log.FirstOrDefault(l => l.Contains("Unable to quench") && l.Contains("05_broken"));
        Assert.Multiple(() =>
        {
            Assert.That(_exitCode, Is.EqualTo(2), "the run did not fail: " + string.Join(" | ", log));
            Assert.That(failure, Is.Not.Null, "no failure line names the script: " + string.Join(" | ", log));
            Assert.That(failure ?? "", Does.Contain("no_such_table_for_this_test").IgnoreCase, "the failure carries the engine's message");
            Assert.That(log.Where(l => Regex.IsMatch(l, @"(^|\n)\s+at ")), Is.Empty, "the progress log carries a stack trace: " + failure);
            _errorLog.Received().Error(Arg.Is<object>(o => o.ToString()!.Contains("05_broken")), Arg.Is<Exception>(e => e != null));
        });
    }

    [Test]
    public void AGeneratedMergeScriptWithAMisspelledKey_IsRefusedAsAProductScriptToo()
    {
        var mark = GeneratedScriptContent.MarkFor("t.tabledata", tokenized: true, ["name"], []);
        File.WriteAllText(Path.Join(_package, "Before", "06_populate.sql"), $"SELECT {mark}'[{{\"Name\":1}}]';");

        var log = Run(new Dictionary<string, string>());

        Assert.Multiple(() =>
        {
            Assert.That(_exitCode, Is.EqualTo(2), string.Join(" | ", log));
            Assert.That(string.Join(" | ", log), Does.Contain("t.tabledata has the key 'Name'"));
        });
    }

    // The scripts after it run in the same session, and the first of them to start a transaction committed what it had done.
    [Test]
    public void AMergeScriptThatFailsOrSkipsItself_LeavesNoChangeBehind_WhateverRunsAfterIt([Values] bool skips)
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("Only a merge script for MySQL and MariaDB opens a transaction of its own.");
        var table = $"`{MainDb}`.`qk_{Guid.NewGuid():N}`";
        AdminExec($"CREATE TABLE {table} (id INT PRIMARY KEY, n INT NOT NULL) ENGINE = InnoDB");
        AdminExec($"INSERT INTO {table} VALUES (1, 5)");
        File.WriteAllText(Path.Join(_package, "Before", "07_populate.sql"),
            $"{MergeScriptHelper.ScriptTransactionMySql}\nUPDATE {table} SET n = 8 WHERE id = 1;\n" +
            (skips ? "SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY'" : $"INSERT INTO {table} VALUES (1, 9)") + ";\nCOMMIT;");
        File.WriteAllText(Path.Join(_package, "Before", "08_later.sql"), "START TRANSACTION; COMMIT;");
        try
        {
            var log = Run(new Dictionary<string, string>());

            Assert.Multiple(() =>
            {
                Assert.That(_exitCode ?? 0, Is.EqualTo(skips ? 0 : 2), string.Join(" | ", log));
                Assert.That(string.Join(" | ", log), skips ? Is.Empty : Does.Contain("07_populate").And.Not.Contain("08_later"));
                Assert.That(AdminScalar($"SELECT n FROM {table}"), Is.EqualTo(5));
            });
        }
        finally
        {
            AdminExec($"DROP TABLE {table}");
        }
    }

    [Test]
    public void AScriptThatLeavesATransactionOpen_LosesNoOtherScriptsWork_OrFailsTheRunByName([Values] bool skips)
    {
        var mark = $"qk_{Guid.NewGuid():N}"[..16];
        var (begin, next, skip) = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ("BEGIN TRANSACTION;", "\nGO\n", "RAISERROR('SCHEMASMITH: SHOULD NOT APPLY', 16, 1);"),
            Platform.PostgreSQL => ("BEGIN;", "\n", "DO $$ BEGIN RAISE EXCEPTION 'SCHEMASMITH: SHOULD NOT APPLY'; END $$;"),
            _ => ("START TRANSACTION;", "\n", "SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'SCHEMASMITH: SHOULD NOT APPLY';")
        };
        // A product script runs in the server's own database, so on PostgreSQL what it leaves is a role, which is not in one.
        var postgres = Platform.GetBasePlatform() == Platform.PostgreSQL;
        var table = Platform.GetBasePlatform() == Platform.SqlServer ? $"[{MainDb}].dbo.{mark}" : $"`{MainDb}`.{mark}";
        string Write(int n) => postgres ? $"CREATE ROLE {mark}_{n};" : $"INSERT INTO {table} (id) VALUES ({n});";
        long Written(int n) => AdminScalar(postgres ? $"SELECT COUNT(*) FROM pg_roles WHERE rolname = '{mark}_{n}'" : $"SELECT COUNT(*) FROM {table} WHERE id = {n}");
        if (!postgres) AdminExec($"CREATE TABLE {table} (id INT NOT NULL)");
        File.WriteAllText(Path.Join(_package, "Before", "07_opens.sql"), $"{begin}{next}{Write(1)}{(skips ? next + skip : "")}");
        File.WriteAllText(Path.Join(_package, "Before", "08_later.sql"), Write(2));
        try
        {
            // SQL Server's run logs the sentinel's own text as an error line, skipped or not.
            var log = string.Join(" | ", Run(new Dictionary<string, string>()));

            Assert.Multiple(() =>
            {
                Assert.That(_exitCode ?? 0, Is.EqualTo(skips ? 0 : 2), log);
                if (!skips) Assert.That(log, Does.Contain("07_opens.sql left a transaction open").And.Contain("08_later.sql"));
                Assert.That((Written(1), Written(2)), Is.EqualTo(skips ? (0L, 1L) : (0L, 0L)), log);
            });
        }
        finally
        {
            if (postgres) foreach (var n in new[] { 1, 2 }) AdminExec($"DROP ROLE IF EXISTS {mark}_{n}");
            else AdminExec($"DROP TABLE {table}");
        }
    }

    // The progress log's ERROR lines from one whole run.
    private List<string> Run(IReadOnlyDictionary<string, string> settings)
    {
        var errors = new List<string>();
        lock (FactoryContainer.SharedLockObject)
        {
            _progressLog.ClearReceivedCalls();
            _errorLog.ClearReceivedCalls();
            _environment.ClearReceivedCalls();
            _exitCode = null;
            _environment.When(e => e.Exit(Arg.Any<int>())).Do(ci => _exitCode ??= ci.Arg<int>());
            _progressLog.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.Arg<object>().ToString()!));
            FactoryContainer.Register(Config);
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            Config["SchemaPackagePath"] = _package;
            foreach (var (key, value) in settings) Config[key] = value;
            try
            {
                Program.Main(["SkipKindlingForge"]);
            }
            finally
            {
                Config["SchemaPackagePath"] = null;
                foreach (var key in settings.Keys) Config[key] = null;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
                _progressLog.ClearSubstitute(ClearOptions.CallActions);
                _environment.ClearSubstitute(ClearOptions.CallActions);
            }
        }
        return errors;
    }

    private long AdminScalar(string sql)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(AdminConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private void AdminExec(string sql)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(AdminConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Join(target, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source)) CopyDirectory(dir, Path.Join(target, Path.GetFileName(dir)));
    }
}
